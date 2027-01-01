using BifrostQL.Core.QueryModel;
using BifrostQL.Ngsql;
using FluentAssertions;
using Npgsql;
using Xunit;

namespace BifrostQL.Integration.Test;

/// <summary>
/// PostgreSQL <c>_search</c> must be able to use the GIN index the full-text-search guide tells
/// operators to create, <c>to_tsvector('english', coalesce(title,'') || ' ' || coalesce(body,''))</c>.
/// The planner matches an expression index only against an identical expression, so the
/// configuration has to reach PostgreSQL as the same constant. Bound as a parameter cast to
/// <c>regconfig</c> it never matched, and every search scanned the whole table.
/// Only runs when BIFROST_TEST_POSTGRES is set.
/// </summary>
[Collection("FtsPostgresIndex")]
public sealed class FtsPostgresIndexTests : IAsyncLifetime
{
    private TestDatabase? _db;
    private string? _connectionString;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.Postgres))
            return;

        _db = await TestDatabases.CreateAsync(TestEngine.Postgres, "fts_idx");
        _connectionString = _db.ConnectionString;
        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        await using var ddl = new NpgsqlCommand(@"
CREATE TABLE articles (id SERIAL PRIMARY KEY, title TEXT, body TEXT);
INSERT INTO articles (title, body)
    SELECT 'title ' || g, 'the quick brown fox number ' || g FROM generate_series(1, 2000) g;
CREATE INDEX articles_fts_idx ON articles
    USING GIN (to_tsvector('english', coalesce(title,'') || ' ' || coalesce(body,'')));
ANALYZE articles;", conn);
        await ddl.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null)
            await _db.DisposeAsync();
    }

    [Theory]
    [InlineData("fox")]
    [InlineData("the \"quick brown\" fox")]
    public async Task Search_with_a_language_uses_the_documented_gin_index(string search)
    {
        Assert.SkipWhen(_connectionString == null, "BIFROST_TEST_POSTGRES environment variable not set");

        var parameters = new SqlParameterCollection();
        var predicate = PostgresDialect.Instance.SearchPredicate(new FtsPredicateRequest(
            TableAlias: "articles",
            TableSchema: "public",
            TableName: "articles",
            ColumnNames: new[] { "title", "body" },
            KeyColumnNames: new[] { "id" },
            Terms: FtsQueryParser.Parse(search),
            Language: "english",
            Parameters: parameters));

        await using var conn = new NpgsqlConnection(_connectionString);
        await conn.OpenAsync();
        await using (var off = new NpgsqlCommand("SET enable_seqscan = off", conn))
            await off.ExecuteNonQueryAsync();

        await using var explain = new NpgsqlCommand(
            $"EXPLAIN SELECT \"articles\".\"id\" FROM \"articles\" AS \"articles\" WHERE {predicate.Sql}", conn);
        foreach (var p in predicate.Parameters)
            explain.Parameters.AddWithValue(p.Name.TrimStart('@'), p.Value ?? DBNull.Value);

        var plan = new List<string>();
        await using (var reader = await explain.ExecuteReaderAsync())
            while (await reader.ReadAsync())
                plan.Add(reader.GetString(0));

        string.Join("\n", plan).Should().Contain("articles_fts_idx",
            "with sequential scans disabled the planner still picks a seq scan unless the "
            + "search expression matches the GIN index; plan:\n" + string.Join("\n", plan));
    }
}
