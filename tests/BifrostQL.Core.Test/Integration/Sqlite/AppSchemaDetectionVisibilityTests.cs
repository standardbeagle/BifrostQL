using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;

namespace BifrostQL.Core.Test.Integration.Sqlite;

/// <summary>
/// App-schema detection through the real loader:
/// <list type="bullet">
/// <item>detection ran after the visible/hidden split, so the Action Scheduler tables the
/// WordPress detector marks <c>visibility: hidden</c> stayed published;</item>
/// <item>detection saw only visible tables, so hiding a signature table (<c>wp_options</c>)
/// silently turned WordPress detection off;</item>
/// <item>the detector's <c>php_serialized</c> column metadata was never applied;</item>
/// <item><c>schema-excluded</c> was accepted but excluded nothing.</item>
/// </list>
/// </summary>
public sealed class AppSchemaDetectionVisibilityTests : IAsyncLifetime
{
    private readonly string _connString =
        $"Data Source=appschema_vis_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            """
            CREATE TABLE wp_users (ID INTEGER PRIMARY KEY, user_login TEXT NOT NULL);
            CREATE TABLE wp_posts (ID INTEGER PRIMARY KEY, post_author INTEGER NOT NULL, post_title TEXT NOT NULL);
            CREATE TABLE wp_options (option_id INTEGER PRIMARY KEY, option_name TEXT NOT NULL, option_value TEXT NOT NULL);
            CREATE TABLE wp_postmeta (meta_id INTEGER PRIMARY KEY, post_id INTEGER NOT NULL, meta_key TEXT NULL, meta_value TEXT NULL);
            CREATE TABLE wp_actionscheduler_actions (action_id INTEGER PRIMARY KEY, hook TEXT NOT NULL);
            """, _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private Task<IDbModel> LoadAsync(params string[] rules)
        => new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(rules)).LoadAsync();

    private static IEnumerable<string> Published(IDbModel model) => model.Tables.Select(t => t.DbName);
    private static IEnumerable<string> Hidden(IDbModel model) => model.HiddenTables.Select(t => t.DbName);

    [Fact]
    public async Task DetectorHiddenActionSchedulerTable_LeavesTheSchema()
    {
        var model = await LoadAsync();

        model.GetMetadataValue(MetadataKeys.AppSchema.Detected).Should().Be("wordpress", "control: WordPress is detected");
        Published(model).Should().Contain("wp_posts", "control: detected tables stay published");
        Published(model).Should().NotContain("wp_actionscheduler_actions");
        Hidden(model).Should().Contain("wp_actionscheduler_actions");
    }

    [Fact]
    public async Task UserVisibility_WinsOverTheDetector()
    {
        var model = await LoadAsync("main.wp_actionscheduler_actions { visibility: visible }");

        Published(model).Should().Contain("wp_actionscheduler_actions");
    }

    [Fact]
    public async Task HiddenSignatureTable_StillDetectsWordPress()
    {
        var model = await LoadAsync("main.wp_options { visibility: hidden }");

        Hidden(model).Should().Contain("wp_options", "control: the user's hide is honoured");
        model.GetMetadataValue(MetadataKeys.AppSchema.Detected).Should().Be("wordpress");
        model.GetTableFromDbName("main", "wp_posts").GetMetadataValue(MetadataKeys.DataType.Title).Should().Be("Posts",
            "the detector's labels still reach the visible tables");
    }

    [Fact]
    public async Task DetectorColumnMetadata_MarksSerializedPhpColumns()
    {
        var model = await LoadAsync();

        var postmeta = model.GetTableFromDbName("main", "wp_postmeta");
        postmeta.ColumnLookup["meta_value"].GetMetadataValue(MetadataKeys.DataType.Type)
            .Should().Be(MetadataKeys.DataType.PhpSerialized);
        postmeta.ColumnLookup["meta_key"].GetMetadataValue(MetadataKeys.DataType.Type)
            .Should().BeNull("control: only the serialized-value column is marked");
    }

    [Fact]
    public async Task SchemaExcluded_MovesTheSchemasTablesToHidden()
    {
        var model = await LoadAsync(":root { schema-excluded: `other, main` }");

        Published(model).Should().BeEmpty();
        Hidden(model).Should().Contain(new[] { "wp_posts", "wp_users" });
    }

    [Fact]
    public async Task SchemaExcluded_OtherSchema_LeavesTablesPublished()
    {
        var model = await LoadAsync(":root { schema-excluded: other }");

        Published(model).Should().Contain(new[] { "wp_posts", "wp_users" });
    }
}
