using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using GraphQL;
using Microsoft.Data.Sqlite;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// A <c>save</c> (and <c>sync</c>) child takes its foreign key from the parent it is nested under,
/// through the link it is nested under, every column of it.
///
/// <para>The child's key column was looked up by the parent's TABLE: the first foreign key of the
/// child that points at that table, whichever link the child was nested under. Under
/// <c>users.follows_by_followee</c> a follow got the parent's key in <c>follower_id</c>, the
/// column of the other link. And only one column was wired: a composite foreign key
/// (<c>(repo_id, child_sha)</c> → <c>commits</c>) got its first column set to whatever single
/// value the parent's insert returned, and its other columns left out.</para>
///
/// <para>Fixture: user 0 (a real key 0) and user 1; repo 1 with commits <c>a</c> and <c>b</c>;
/// <c>commit_parents</c> has two composite foreign keys to <c>commits</c>.</para>
/// </summary>
public sealed class SaveForeignKeyWiringTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_save_fk_wiring_test;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        foreach (var drop in new[] { "commit_parents", "commits", "repos", "follows", "users" })
            await Exec($"DROP TABLE IF EXISTS {drop}");
        await Exec("CREATE TABLE users (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("""
            CREATE TABLE follows (
                follower_id INTEGER NOT NULL REFERENCES users(id),
                followee_id INTEGER NOT NULL REFERENCES users(id),
                weight INTEGER NOT NULL,
                PRIMARY KEY (follower_id, followee_id))
            """);
        await Exec("CREATE TABLE repos (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("""
            CREATE TABLE commits (
                repo_id INTEGER NOT NULL REFERENCES repos(id),
                sha TEXT NOT NULL,
                message TEXT NOT NULL,
                PRIMARY KEY (repo_id, sha))
            """);
        await Exec("""
            CREATE TABLE commit_parents (
                repo_id INTEGER NOT NULL,
                child_sha TEXT NOT NULL,
                parent_sha TEXT NOT NULL,
                ord INTEGER NOT NULL,
                PRIMARY KEY (repo_id, child_sha, parent_sha),
                FOREIGN KEY (repo_id, child_sha) REFERENCES commits(repo_id, sha),
                FOREIGN KEY (repo_id, parent_sha) REFERENCES commits(repo_id, sha))
            """);
        await Exec("INSERT INTO users(id, name) VALUES (0, 'zero'), (1, 'one'), (2, 'two')");
        await Exec("INSERT INTO repos(id, name) VALUES (1, 'r')");
        await Exec("INSERT INTO commits(repo_id, sha, message) VALUES (1, 'a', 'first'), (1, 'b', 'second')");
        _model = await new DbModelLoader(
            new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<List<string>> RowsAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await using var reader = await cmd.ExecuteReaderAsync();
        var rows = new List<string>();
        while (await reader.ReadAsync())
            rows.Add(string.Join("|", Enumerable.Range(0, reader.FieldCount).Select(i => Convert.ToString(reader.GetValue(i)))));
        return rows;
    }

    private async Task ExecuteOkAsync(string mutation)
    {
        var schema = DbSchema.FromModel(_model);
        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap { Transformers = Array.Empty<IMutationTransformer>() });
        await using var provider = services.BuildServiceProvider();
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = new SqliteDbConnFactory(ConnString),
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance),
            });
        });
        result.Errors.Should().BeNullOrEmpty(string.Join("; ", result.Errors?.Select(e => e.Message) ?? Array.Empty<string>()));
    }

    [Fact]
    public async Task Save_ChildUnderEitherOfTwoLinksToOneParent_GetsTheParentKeyInThatLinksColumn()
    {
        await ExecuteOkAsync("""
            mutation { users(save: { id: 0, name: "zero!",
                follows_by_follower: [ { followee_id: 1, weight: 3 } ],
                follows_by_followee: [ { follower_id: 2, weight: 4 } ] }) }
            """);

        (await RowsAsync("SELECT follower_id, followee_id, weight FROM follows ORDER BY weight"))
            .Should().Equal("0|1|3", "2|0|4");
    }

    [Fact]
    public async Task Save_NewCompositeParentsAndAChildEdge_WiresEveryColumnOfTheCompositeKey()
    {
        await ExecuteOkAsync("""
            mutation { repos(save: { id: 1, name: "r2",
                commits: [
                    { sha: "p", message: "new parent" },
                    { sha: "c", message: "merge",
                      commit_parents_by_repo_child_sha: [ { parent_sha: "p", ord: 1 }, { parent_sha: "b", ord: 0 } ] } ] }) }
            """);

        (await RowsAsync("SELECT repo_id, sha FROM commits WHERE sha IN ('p', 'c') ORDER BY sha")).Should().Equal("1|c", "1|p");
        (await RowsAsync("SELECT repo_id, child_sha, parent_sha FROM commit_parents ORDER BY ord"))
            .Should().Equal("1|c|b", "1|c|p");
    }

    [Fact]
    public async Task Save_ExistingCompositeParent_WiresEveryColumnIntoTheNewChild()
    {
        await ExecuteOkAsync("""
            mutation { commits(save: { repo_id: 1, sha: "b", message: "second!",
                commit_parents_by_repo_child_sha: [ { parent_sha: "a", ord: 0 } ] }) }
            """);

        (await RowsAsync("SELECT repo_id, child_sha, parent_sha FROM commit_parents")).Should().Equal("1|b|a");
    }
}
