using BifrostQL.Core.Model;
using BifrostQL.Core.Schema;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Integration.Sqlite;

/// <summary>
/// A WordPress network keeps each further site's tables under its own prefix (<c>wp_2_</c>) next
/// to the main site's, and all sites share <c>wp_users</c>. Every <c>wp_2_</c> table is in the
/// <c>wp_</c> group by name too, so a link could reach the main site's row with the same id.
/// </summary>
public sealed class WordPressNetworkTests : IAsyncLifetime
{
    private readonly string _connString =
        $"Data Source=wp_network_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        static string Site(string prefix) =>
            $"""
            CREATE TABLE {prefix}posts (ID INTEGER PRIMARY KEY, post_author INTEGER NOT NULL, post_title TEXT NOT NULL);
            CREATE TABLE {prefix}postmeta (meta_id INTEGER PRIMARY KEY, post_id INTEGER NOT NULL, meta_key TEXT NULL, meta_value TEXT NULL);
            CREATE TABLE {prefix}options (option_id INTEGER PRIMARY KEY, option_name TEXT NOT NULL, option_value TEXT NOT NULL);
            CREATE TABLE {prefix}terms (term_id INTEGER PRIMARY KEY, name TEXT NOT NULL);
            CREATE TABLE {prefix}plugin_likes (like_id INTEGER PRIMARY KEY, post_id INTEGER NOT NULL, user_id INTEGER NOT NULL);
            """;
        await using var cmd = new SqliteCommand(
            "CREATE TABLE wp_users (ID INTEGER PRIMARY KEY, user_login TEXT NOT NULL);" +
            "CREATE TABLE wp_usermeta (umeta_id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, meta_key TEXT NULL, meta_value TEXT NULL);" +
            Site("wp_") + Site("wp_2_"), _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private Task<IDbModel> LoadAsync(params string[] rules)
        => new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(rules)).LoadAsync();

    private static IEnumerable<string> ParentsOf(IDbModel model, string table) =>
        model.GetTableFromDbName("main", table).SingleLinks.Values.Select(l => l.ParentTable.DbName);

    private static IEnumerable<string> ChildrenOf(IDbModel model, string table) =>
        model.GetTableFromDbName("main", table).MultiLinks.Values.Select(l => l.ChildTable.DbName);

    [Theory]
    [InlineData("")]
    [InlineData(":root { auto-detect-app: disabled }")]
    [InlineData(":root { prefix-groups: `wp_=main, wp_2_=second` }")]
    [InlineData(":root { auto-detect-app: disabled; prefix-groups: `wp_=main, wp_2_=second` }")]
    public async Task SecondSite_LinksToItsOwnPosts(string rule)
    {
        var model = await LoadAsync(rule.Length == 0 ? [] : [rule]);

        ParentsOf(model, "wp_2_postmeta").Should().Equal("wp_2_posts");
        ParentsOf(model, "wp_postmeta").Should().Equal("wp_posts");
        ChildrenOf(model, "wp_posts").Should().NotContain(c => c.StartsWith("wp_2_"));
    }

    [Theory]
    [InlineData("")]
    [InlineData(":root { auto-detect-app: disabled }")]
    public async Task SecondSite_PluginTable_LinksToItsOwnPostsAndTheSharedUsers(string rule)
    {
        var model = await LoadAsync(rule.Length == 0 ? [] : [rule]);

        ParentsOf(model, "wp_2_plugin_likes").Should().BeEquivalentTo("wp_2_posts", "wp_users");
    }

    [Theory]
    [InlineData("")]
    [InlineData(":root { auto-detect-app: disabled }")]
    public async Task Term_LinksNeitherToTheOtherSitesTermNorToItself(string rule)
    {
        var model = await LoadAsync(rule.Length == 0 ? [] : [rule]);

        ParentsOf(model, "wp_2_terms").Should().BeEmpty();
        ParentsOf(model, "wp_terms").Should().BeEmpty();
    }

    [Theory]
    [InlineData("main.wp_2_posts { visibility: hidden }")]
    [InlineData("main.wp_2_posts { visibility: hidden }", ":root { auto-detect-app: disabled }")]
    public async Task HiddenPostsOfTheSecondSite_AreNotReplacedByTheMainSites(params string[] rules)
    {
        var model = await LoadAsync(rules);

        ParentsOf(model, "wp_2_postmeta").Should().BeEmpty();
        ParentsOf(model, "wp_2_plugin_likes").Should().Equal("wp_users");
    }

    [Fact]
    public async Task SecondSite_IsDetected_WithTheSharedAuthorAndItsOwnMeta()
    {
        var model = await LoadAsync();

        ParentsOf(model, "wp_2_posts").Should().Equal("wp_users");
        model.EavConfigs.Should().Contain(c => c.MetaTableDbName == "wp_2_postmeta" && c.ParentTableDbName == "wp_2_posts");
        model.GetTableFromDbName("main", "wp_2_posts").GetMetadataValue(MetadataKeys.DataType.Title).Should().Be("Posts");
    }

    [Theory]
    [InlineData("wp_users", "wp_usermeta")]
    [InlineData("wp_posts", "wp_postmeta")]
    [InlineData("wp_2_posts", "wp_2_postmeta")]
    public async Task HiddenMetaParent_KeepsTheConfigurationValid(string parent, string meta)
    {
        var model = await LoadAsync(
            $"main.{parent} {{ visibility: hidden }}", "main.wp_usermeta { visibility: visible }");

        var validate = () => ModelConfigValidator.Validate(model);

        validate.Should().NotThrow();
        model.Tables.Select(t => t.DbName).Should().Contain(meta).And.NotContain(parent);
        model.EavConfigs.Should().HaveCount(2, "the other sites' and users' meta tables keep theirs");
    }

    [Fact]
    public async Task ProfileThatHidesAMetaParent_DoesNotWiden()
    {
        var model = await LoadAsync();
        var profile = await LoadAsync("main.wp_posts { visibility: hidden }");

        ProfileOverlayGuard.FindWidening(model, profile).Should().BeEmpty();
    }
}
