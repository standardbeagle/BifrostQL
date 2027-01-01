using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Integration.Sqlite;

/// <summary>
/// WordPress and Drupal keep account data that only the application itself uses next to what an
/// API shows. Those columns and tables are hidden unless the metadata says <c>visibility: visible</c>.
/// </summary>
public sealed class AppSchemaAccountDefaultsTests : IAsyncLifetime
{
    private const string WordPressAccounts =
        """
        CREATE TABLE wp_users (ID INTEGER PRIMARY KEY, user_login TEXT NOT NULL, user_pass TEXT NOT NULL DEFAULT '', user_activation_key TEXT NOT NULL DEFAULT '');
        CREATE TABLE wp_usermeta (umeta_id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, meta_key TEXT NULL, meta_value TEXT NULL);
        """;

    private const string WordPress = WordPressAccounts +
        """
        CREATE TABLE wp_posts (ID INTEGER PRIMARY KEY, post_author INTEGER NOT NULL, post_title TEXT NOT NULL);
        CREATE TABLE wp_postmeta (meta_id INTEGER PRIMARY KEY, post_id INTEGER NOT NULL, meta_key TEXT NULL, meta_value TEXT NULL);
        CREATE TABLE wp_options (option_id INTEGER PRIMARY KEY, option_name TEXT NOT NULL, option_value TEXT NOT NULL);
        CREATE TABLE wp_signups (signup_id INTEGER PRIMARY KEY, user_login TEXT NOT NULL, activation_key TEXT NOT NULL);
        """;

    private const string Drupal =
        """
        CREATE TABLE node (nid INTEGER PRIMARY KEY, vid INTEGER NULL);
        CREATE TABLE node_field_data (nid INTEGER PRIMARY KEY, uid INTEGER NOT NULL, title TEXT NOT NULL);
        CREATE TABLE users_field_data (uid INTEGER PRIMARY KEY, name TEXT NOT NULL, pass TEXT NULL, mail TEXT NULL);
        CREATE TABLE sessions (sid TEXT PRIMARY KEY, uid INTEGER NOT NULL, hostname TEXT NOT NULL, session BLOB NULL);
        """;

    private readonly string _connString =
        $"Data Source=appschema_accounts_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private async Task<IDbModel> LoadAsync(string ddl, params string[] rules)
    {
        await using var cmd = new SqliteCommand(ddl, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
        var model = await new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(rules)).LoadAsync();
        ModelConfigValidator.Validate(model);
        return model;
    }

    private static IEnumerable<string> Published(IDbModel model) => model.Tables.Select(t => t.DbName);

    private static IEnumerable<string> HiddenColumns(IDbModel model, string table) =>
        model.GetTableFromDbName("main", table).Columns
            .Where(c => c.CompareMetadata(MetadataKeys.Ui.Visibility, MetadataKeys.Ui.Hidden))
            .Select(c => c.ColumnName);

    [Theory]
    [InlineData(WordPress)]
    [InlineData(WordPressAccounts)]
    [InlineData(WordPress + Drupal)]
    public async Task WordPress_AccountColumnsAndUserMeta_AreHidden(string ddl)
    {
        var model = await LoadAsync(ddl);

        HiddenColumns(model, "wp_users").Should().BeEquivalentTo("user_pass", "user_activation_key");
        Published(model).Should().Contain("wp_users").And.NotContain("wp_usermeta");
        model.EavConfigs.Should().NotContain(c => c.MetaTableDbName == "wp_usermeta");
    }

    [Fact]
    public async Task WordPress_TheRestStaysAsItWas()
    {
        var model = await LoadAsync(WordPress);

        model.EavConfigs.Should().ContainSingle(c => c.MetaTableDbName == "wp_postmeta");
        HiddenColumns(model, "wp_signups").Should().Equal("activation_key");
        HiddenColumns(model, "wp_posts").Should().BeEmpty();
        Published(model).Should().Contain("wp_options");
    }

    [Theory]
    [InlineData(Drupal)]
    [InlineData(WordPress + Drupal)]
    public async Task Drupal_PassAndSessions_AreHidden(string ddl)
    {
        var model = await LoadAsync(ddl);

        HiddenColumns(model, "users_field_data").Should().Equal("pass");
        Published(model).Should().Contain("users_field_data").And.NotContain("sessions");
    }

    [Fact]
    public async Task AnExplicitVisible_Wins()
    {
        var model = await LoadAsync(WordPress + Drupal,
            "main.wp_users.user_pass { visibility: visible }",
            "main.wp_usermeta { visibility: visible }",
            "main.users_field_data.pass { visibility: visible }",
            "main.sessions { visibility: visible }");

        HiddenColumns(model, "wp_users").Should().Equal("user_activation_key");
        HiddenColumns(model, "users_field_data").Should().BeEmpty();
        Published(model).Should().Contain(new[] { "wp_usermeta", "sessions" });
        model.EavConfigs.Should().Contain(c => c.MetaTableDbName == "wp_usermeta");
    }

    /// <summary>A host that already guards these names with rules of its own must still load.</summary>
    [Theory]
    [InlineData("main.wp_users { policy-actions: read; policy-read-deny: user_pass, user_activation_key }")]
    [InlineData("main.wp_usermeta { policy-actions: read; policy-read-deny: meta_value }")]
    [InlineData("main.wp_usermeta { eav-parent: wp_users; eav-fk: user_id; eav-key: meta_key; eav-value: meta_value }")]
    [InlineData("main.wp_usermeta { label: meta_key }")]
    public async Task RulesThatNameTheHiddenData_StillLoad(string rule)
    {
        var model = await LoadAsync(WordPress, rule);

        HiddenColumns(model, "wp_users").Should().BeEquivalentTo("user_pass", "user_activation_key");
        Published(model).Should().NotContain("wp_usermeta");
    }

    [Theory]
    [InlineData(":root { auto-detect-app: disabled }")]
    [InlineData(":root { app-schema: none }")]
    public async Task DetectionTurnedOff_HidesNothing(string rule)
    {
        var model = await LoadAsync(WordPress + Drupal, rule);

        HiddenColumns(model, "wp_users").Should().BeEmpty();
        Published(model).Should().Contain(new[] { "wp_usermeta", "sessions" });
    }

    [Fact]
    public async Task TablesThatOnlyShareAName_AreLeftAlone()
    {
        var model = await LoadAsync(
            """
            CREATE TABLE sessions (id INTEGER PRIMARY KEY, title TEXT NOT NULL);
            CREATE TABLE app_usermeta (id INTEGER PRIMARY KEY, user_id INTEGER NOT NULL, meta_value TEXT NULL);
            CREATE TABLE users (id INTEGER PRIMARY KEY, pass TEXT NULL);
            """);

        Published(model).Should().Contain(new[] { "sessions", "app_usermeta", "users" });
        HiddenColumns(model, "users").Should().BeEmpty();
    }
}
