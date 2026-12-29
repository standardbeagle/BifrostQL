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
/// A GraphQL <c>sync</c> reports its root write to the mutation observers the way the row
/// actually went: an existing root that changed is an Update carrying its affected-row count,
/// and a root the diff left alone raises no event. The sync resolver used to notify every sync
/// as an Insert with no affected-row count, so a no-op sync looked like a new row. A submitted
/// node deeper than the sync's depth bound is refused rather than dropped.
/// </summary>
public sealed class TreeSyncRootNotificationTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_tree_sync_root_notification;Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;
    private IDbModel _model = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();

        foreach (var drop in new[] { "replies", "comments", "posts", "blogs" })
            await Exec($"DROP TABLE IF EXISTS {drop}");

        await Exec("CREATE TABLE blogs (id INTEGER PRIMARY KEY, name TEXT NOT NULL)");
        await Exec("CREATE TABLE posts (id INTEGER PRIMARY KEY, blog_id INTEGER NOT NULL REFERENCES blogs(id), title TEXT NOT NULL)");
        await Exec("CREATE TABLE comments (id INTEGER PRIMARY KEY, post_id INTEGER NOT NULL REFERENCES posts(id), body TEXT NOT NULL)");
        await Exec("CREATE TABLE replies (id INTEGER PRIMARY KEY, comment_id INTEGER NOT NULL REFERENCES comments(id), body TEXT NOT NULL)");
        await Exec("INSERT INTO blogs(id, name) VALUES (1, 'same')");

        _model = await new DbModelLoader(
            new SqliteDbConnFactory(ConnString), new MetadataLoader(Array.Empty<string>())).LoadAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Fact]
    public async Task Sync_ThatChangesAnExistingRoot_NotifiesAnUpdate_WithItsAffectedRows()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync("mutation { blogs(sync: { id: 1, name: \"renamed\" }) }", observer);

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT name FROM blogs WHERE id = 1")).Should().Be("renamed");
        observer.Seen.Should().ContainSingle()
            .Which.Should().Be(("blogs", MutationType.Update, (int?)1));
    }

    [Fact]
    public async Task Sync_ThatLeavesTheRootAsItWas_RaisesNoRootEvent()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync(
            "mutation { blogs(sync: { id: 1, name: \"same\", posts: [ { title: \"child\" } ] }) }", observer);

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT COUNT(*) FROM posts WHERE blog_id = 1 AND title = 'child'"))
            .Should().Be(1L, "control: the sync ran and wrote its child");
        observer.Seen.Should().BeEmpty("the root row was not written, so no root write event is due");
    }

    [Fact]
    public async Task Sync_OfANewRoot_NotifiesAnInsert()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync("mutation { blogs(sync: { name: \"fresh\" }) }", observer);

        result.Errors.Should().BeNullOrEmpty();
        observer.Seen.Should().ContainSingle()
            .Which.Should().Be(("blogs", MutationType.Insert, (int?)1));
    }

    [Fact]
    public async Task Sync_DeeperThanTheDepthBound_IsRefused_AndWritesNothing()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync(
            """
            mutation { blogs(sync: { name: "deep", posts: [ { title: "p", comments: [ { body: "c",
              replies: [ { body: "too deep" } ] } ] } ] }) }
            """, observer);

        result.Errors.Should().ContainSingle()
            .Which.Message.Should().Be("Sync tree exceeds the maximum depth of 3.");
        (await ScalarAsync("SELECT COUNT(*) FROM blogs WHERE name = 'deep'")).Should().Be(0L);
        (await ScalarAsync("SELECT COUNT(*) FROM replies")).Should().Be(0L);
        observer.Seen.Should().BeEmpty();
    }

    [Fact]
    public async Task Sync_AtTheDepthBound_WritesEveryLevel()
    {
        // Control for the refusal: three levels are within the bound.
        var result = await ExecuteAsync(
            """mutation { blogs(sync: { name: "three", posts: [ { title: "p", comments: [ { body: "c" } ] } ] }) }""",
            new RecordingObserver());

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT COUNT(*) FROM comments WHERE body = 'c'")).Should().Be(1L);
    }

    // An explicit save states its own verbs, so a root update or delete that matches no row
    // (a missing key, or one a tenant/policy filter scopes away) is not an error. It changed
    // nothing, so it must raise no event: observers (workflow triggers, metrics) used to hear
    // it as a write of the caller's submitted data.
    [Fact]
    public async Task Save_UpdateOfAnExistingRoot_NotifiesAnUpdate_WithItsAffectedRows()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync("mutation { blogs(save: { id: 1, name: \"saved\" }) }", observer);

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT name FROM blogs WHERE id = 1")).Should().Be("saved");
        observer.Seen.Should().ContainSingle()
            .Which.Should().Be(("blogs", MutationType.Update, (int?)1));
    }

    [Fact]
    public async Task Save_UpdateOfARootThatMatchesNoRow_RaisesNoEvent()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync("mutation { blogs(save: { id: 99, name: \"ghost\" }) }", observer);

        result.Errors.Should().BeNullOrEmpty();
        (await ScalarAsync("SELECT COUNT(*) FROM blogs WHERE id = 99 OR name = 'ghost'")).Should().Be(0L);
        observer.Seen.Should().BeEmpty("the update matched no row, so nothing was written");
    }

    [Fact]
    public async Task Save_DeleteOfARootThatMatchesNoRow_RaisesNoEvent()
    {
        var observer = new RecordingObserver();

        var result = await ExecuteAsync("mutation { blogs(save: { id: 99, _op: delete }) }", observer);

        result.Errors.Should().BeNullOrEmpty();
        observer.Seen.Should().BeEmpty("the delete matched no row, so nothing was written");
    }

    private async Task Exec(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    private async Task<object?> ScalarAsync(string sql)
    {
        await using var cmd = new SqliteCommand(sql, _keepAlive);
        return await cmd.ExecuteScalarAsync();
    }

    private async Task<ExecutionResult> ExecuteAsync(string mutation, IMutationObserver observer)
    {
        var schema = DbSchema.FromModel(_model);
        var factory = new SqliteDbConnFactory(ConnString);

        var services = new ServiceCollection();
        services.AddSingleton<IMutationTransformers>(new MutationTransformersWrap
        {
            Transformers = Array.Empty<IMutationTransformer>(),
        });
        services.AddSingleton(new MutationObservers(new[] { observer }));
        await using var provider = services.BuildServiceProvider();

        return await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = mutation;
            options.RequestServices = provider;
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["connFactory"] = factory,
                ["model"] = _model,
                ["tableReaderFactory"] = new SqlExecutionManager(_model, schema, NullQueryTransformerService.Instance),
            });
        });
    }

    private sealed class RecordingObserver : IMutationObserver
    {
        public List<(string Table, MutationType Type, int? AffectedRows)> Seen { get; } = new();

        public ValueTask OnMutationAsync(MutationObserverContext context)
        {
            Seen.Add((context.Table.DbName, context.MutationType, context.AffectedRows));
            return ValueTask.CompletedTask;
        }
    }
}
