using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.SavedObjects;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// H-53: a quickstart reopened by its file path (Connect SQLite, a recent connection, the command
/// line) was a second database to the desktop: Quick Start filed its profiles and saved objects
/// under <c>quickstart|&lt;schema&gt;</c>, the path connect under <c>sqlite|&lt;path&gt;</c>, and
/// the bundled profiles were dropped. One <c>.db</c> had two profile files.
/// </summary>
public sealed class QuickstartIdentityTests : IDisposable
{
    private const string Schema = "crm";
    private const string Owner = SavedObjectOwner.Anonymous;

    private readonly string _configDir = Directory.CreateTempSubdirectory("h53-config-").FullName;
    // A quickstart file name (QuickstartSchemas.NewFilePath) on a date no real run uses, unique per test.
    private readonly string _dbPath = QuickstartSchemas.NewFilePath(Schema,
        new DateTime(2000, 1, 1, 0, 0, 0, DateTimeKind.Utc).AddSeconds(Random.Shared.Next(1, 30_000_000)));
    private readonly ConnectionState _state = new();
    private readonly BifrostProfileRegistry _registry = new();
    private readonly IServiceProvider _services;

    public QuickstartIdentityTests()
    {
        _state.VaultPath = Path.Combine(_configDir, "vault.json");
        _services = new ServiceCollection().AddSingleton(_registry).BuildServiceProvider();
    }

    public void Dispose()
    {
        try { Directory.Delete(_configDir, recursive: true); } catch (IOException) { }
    }

    private string ConnectionString => $"Data Source={_dbPath}";

    // As the quickstart stream activates the database it just made.
    private ActiveConnection AsQuickStart => new(ConnectionString, BifrostDbProvider.Sqlite, SavedObjectScopes.Quickstart(Schema));

    // As /api/sqlite/connect, a recent connection and the command line activate a file.
    private ActiveConnection ByPath => new(ConnectionString, BifrostDbProvider.Sqlite);

    private Task Activate(ActiveConnection connection, string? profileSchema)
        => _state.ActivateAsync(_services, connection, profileSchema, CancellationToken.None);

    private static ProfileDef Profile(string name) => new() { Name = name, Metadata = new[] { "main.Contact { chat-connector: explore }" } };

    [Fact]
    public void A_quickstart_file_names_its_schema_and_other_files_do_not()
    {
        QuickstartSchemas.SchemaOfFile(_dbPath).Should().Be(Schema);
        QuickstartSchemas.SchemaOfFile(QuickstartSchemas.NewFilePath("project-tracker", DateTime.UtcNow)).Should().Be("project-tracker");

        QuickstartSchemas.SchemaOfFile(Path.Combine(_configDir, Path.GetFileName(_dbPath))).Should().BeNull("not in the temp folder");
        QuickstartSchemas.SchemaOfFile(QuickstartSchemas.NewFilePath("no-such-schema", DateTime.UtcNow)).Should().BeNull();
        QuickstartSchemas.SchemaOfFile(Path.Combine(Path.GetTempPath(), "crm.db")).Should().BeNull();
        QuickstartSchemas.SchemaOfFile(":memory:").Should().BeNull();
    }

    [Fact]
    public async Task A_quickstart_reopened_by_path_keeps_its_bundled_and_saved_profiles()
    {
        await Activate(AsQuickStart, Schema);
        await ProfileActivation.SaveUserProfileAsync(_state, _state.Active!, Profile("sales"));

        await Activate(ByPath, profileSchema: null);

        _state.Active!.SavedObjectScope.Should().Be(SavedObjectScopes.Quickstart(Schema));
        _state.Active.ProfileSchema.Should().Be(Schema);
        _registry.Get("showcase").Should().NotBeNull("the crm quickstart's bundled profile");
        _registry.Get("sales").Should().NotBeNull("the profile saved while Quick Start had it open");
        ProfileActivation.UserProfilePath(_state, _state.Active).Should().Be(ProfileActivation.UserProfilePath(_state, AsQuickStart));
    }

    [Fact]
    public void The_startup_connection_to_a_quickstart_file_is_the_quickstart()
    {
        _state.SetInitial(ConnectionString, BifrostDbProvider.Sqlite);

        _state.Active!.SavedObjectScope.Should().Be(SavedObjectScopes.Quickstart(Schema));
        _state.Active.ProfileSchema.Should().Be(Schema);
    }

    [Fact]
    public async Task Profiles_saved_under_the_path_before_the_fix_are_merged_once_and_the_old_file_kept()
    {
        // The split this fix ends: a profile file under the path's fingerprint, and one under the quickstart's.
        var formerPath = ProfileActivation.UserProfilePath(_state, ByPath);
        await ProfileActivation.SaveUserProfileAsync(_state, ByPath, Profile("by-path"));
        await ProfileActivation.SaveUserProfileAsync(_state, ByPath, Profile("both") with { Label = "path copy" });
        await ProfileActivation.SaveUserProfileAsync(_state, AsQuickStart, Profile("both") with { Label = "quickstart copy" });
        File.Exists(formerPath).Should().BeTrue();

        await Activate(ByPath, profileSchema: null);

        _registry.Get("by-path").Should().NotBeNull();
        _registry.Get("both")!.Label.Should().Be("quickstart copy", "the identity's own file wins a name both hold");
        File.Exists(formerPath).Should().BeFalse();
        File.Exists(formerPath + ProfileActivation.MigratedSuffix).Should().BeTrue("nothing the author wrote is deleted");
        (await ProfileActivation.LoadUserAsync(_state, _state.Active!)).Select(p => p.Name).Should().BeEquivalentTo("both", "by-path");
    }

    [Fact]
    public async Task Saved_objects_follow_the_quickstart_whichever_way_it_was_opened()
    {
        var files = new FileSavedObjectStore(Path.Combine(_configDir, "saved"));
        var store = new ConnectionScopedSavedObjectStore(files, _state);
        await Activate(AsQuickStart, Schema);
        await store.PutAsync(Owner, Saved("from-quickstart"));
        // An object saved before the fix while the file was open by path: the path partition.
        await Activate(ByPath with { SavedObjectScope = SavedObjectScopes.FromConnectionString(BifrostDbProvider.Sqlite, ConnectionString) }, null);
        await store.PutAsync(Owner, Saved("from-path"));
        // Another database: neither is listed there.
        await Activate(new ActiveConnection($"Data Source={Path.Combine(_configDir, "other.db")}", BifrostDbProvider.Sqlite), null);
        (await store.ListAsync(Owner, SavedObjectType.Dashboard)).Should().BeEmpty();

        await Activate(ByPath, profileSchema: null);

        (await store.ListAsync(Owner, SavedObjectType.Dashboard)).Select(o => o.Id).Should().BeEquivalentTo("from-quickstart", "from-path");
        var former = (await store.GetAsync(Owner, SavedObjectType.Dashboard, "from-path"))!;
        await store.PutAsync(Owner, former with { Name = "Edited" });
        (await store.ListAsync(Owner, SavedObjectType.Dashboard)).Select(o => o.Id).Should().BeEquivalentTo("from-quickstart", "from-path");
        (await store.GetAsync(Owner, SavedObjectType.Dashboard, "from-path"))!.Name.Should().Be("Edited");
        // The path partition alone no longer holds it: the save moved it to the quickstart's.
        await Activate(ByPath with { SavedObjectScope = SavedObjectScopes.FromConnectionString(BifrostDbProvider.Sqlite, ConnectionString) }, null);
        (await store.GetAsync(Owner, SavedObjectType.Dashboard, "from-path")).Should().BeNull();
    }

    private static SavedObject Saved(string id) => new()
    {
        Id = id,
        Type = SavedObjectType.Dashboard,
        Name = id,
        Definition = JsonDocument.Parse("""{"table":"main.Contact"}""").RootElement.Clone(),
    };
}
