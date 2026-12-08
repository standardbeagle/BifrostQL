using System.Text.Json;
using BifrostQL.Core.Model;
using BifrostQL.Core.SavedObjects;
using BifrostQL.UI.Web;
using FluentAssertions;
using Microsoft.Extensions.DependencyInjection;
using Xunit;

namespace BifrostQL.UI.Tests;

/// <summary>
/// R2-06: "Orders with customers", saved on SQL Server (it names dbo.orders), was listed on
/// MySQL. The desktop store was one directory for every database the process connected to.
/// </summary>
public sealed class ConnectionScopedSavedObjectStoreTests : IDisposable
{
    private readonly string _dir = Path.Combine(Path.GetTempPath(), $"bifrost-scoped-{Guid.NewGuid():N}");
    private readonly ConnectionState _state = new();
    private readonly IServiceProvider _services = new ServiceCollection().BuildServiceProvider();
    private readonly FileSavedObjectStore _files;
    private readonly ConnectionScopedSavedObjectStore _store;
    private const string Owner = SavedObjectOwner.Anonymous;

    private static readonly ActiveConnection SqlServer = new("Server=db;Database=shop;User Id=sa;Password=a",
        BifrostDbProvider.SqlServer, SavedObjectScopes.Vault("sqlserver", "db", 1433, "shop", null, null));
    private static readonly ActiveConnection MySql = new("Server=db;Database=shop;Uid=root;Pwd=b",
        BifrostDbProvider.MySql, SavedObjectScopes.Vault("mysql", "db", 3306, "shop", null, null));

    public ConnectionScopedSavedObjectStoreTests()
    {
        _files = new FileSavedObjectStore(_dir);
        _store = new ConnectionScopedSavedObjectStore(_files, _state);
    }

    public void Dispose()
    {
        if (Directory.Exists(_dir))
            Directory.Delete(_dir, recursive: true);
    }

    private Task Connect(ActiveConnection connection) => _state.ActivateAsync(_services, connection, null, CancellationToken.None);

    private static SavedObject Object(SavedObjectType type, string id, int version = 0) => new()
    {
        Id = id,
        Type = type,
        Name = "Orders with customers",
        Definition = JsonDocument.Parse("""{"tables":["dbo.orders","dbo.customers"]}""").RootElement.Clone(),
        Version = version,
    };

    public static TheoryData<SavedObjectType> Kinds()
    {
        var data = new TheoryData<SavedObjectType>();
        foreach (var kind in Enum.GetValues<SavedObjectType>())
            data.Add(kind);
        return data;
    }

    [Theory]
    [MemberData(nameof(Kinds))]
    public async Task An_object_is_listed_only_on_the_database_it_was_saved_on(SavedObjectType kind)
    {
        await Connect(SqlServer);
        await _store.PutAsync(Owner, Object(kind, "orders-with-customers"));
        (await _store.ListAsync(Owner, kind)).Select(o => o.Id).Should().Equal("orders-with-customers");

        await Connect(MySql);
        (await _store.ListAsync(Owner, kind)).Should().BeEmpty();
        (await _store.ListAsync(Owner, null)).Should().BeEmpty();
        (await _store.GetAsync(Owner, kind, "orders-with-customers")).Should().BeNull();

        await Connect(SqlServer);
        (await _store.GetAsync(Owner, kind, "orders-with-customers")).Should().NotBeNull();
    }

    [Fact]
    public async Task The_same_id_saved_on_two_databases_is_two_objects()
    {
        await Connect(SqlServer);
        await _store.PutAsync(Owner, Object(SavedObjectType.Query, "q"));
        await Connect(MySql);
        var created = await _store.PutAsync(Owner, Object(SavedObjectType.Query, "q"));
        created.Version.Should().Be(1, "a save on another database is a create there, not a conflict");
        await _store.DeleteAsync(Owner, SavedObjectType.Query, "q");

        await Connect(SqlServer);
        (await _store.GetAsync(Owner, SavedObjectType.Query, "q")).Should().NotBeNull();
    }

    [Fact]
    public async Task An_object_from_before_the_partition_is_listed_everywhere_until_it_is_saved()
    {
        // Written by the unscoped store, as every object before this change was.
        await _files.PutAsync(Owner, Object(SavedObjectType.Query, "legacy"));

        await Connect(MySql);
        (await _store.ListAsync(Owner, SavedObjectType.Query)).Select(o => o.Id).Should().Equal("legacy");
        await Connect(SqlServer);
        var legacy = (await _store.GetAsync(Owner, SavedObjectType.Query, "legacy"))!;

        var moved = await _store.PutAsync(Owner, legacy with { Name = "Edited" });
        moved.Name.Should().Be("Edited");
        (await _store.ListAsync(Owner, SavedObjectType.Query)).Select(o => o.Id).Should().Equal("legacy");

        await Connect(MySql);
        (await _store.ListAsync(Owner, SavedObjectType.Query)).Should().BeEmpty("the save filed it under SQL Server");
    }

    [Fact]
    public async Task A_stale_save_of_an_object_from_before_the_partition_is_a_conflict()
    {
        await _files.PutAsync(Owner, Object(SavedObjectType.Query, "legacy"));
        await Connect(SqlServer);
        await _store.Invoking(s => s.PutAsync(Owner, Object(SavedObjectType.Query, "legacy", version: 0)))
            .Should().ThrowAsync<SavedObjectVersionConflictException>();
    }

    [Fact]
    public async Task With_nothing_connected_the_owner_partition_is_used_as_it_is()
    {
        await _store.PutAsync(Owner, Object(SavedObjectType.Report, "r"));
        (await _files.GetAsync(Owner, SavedObjectType.Report, "r")).Should().NotBeNull();
    }

    [Fact]
    public void A_connection_string_scope_ignores_credentials_and_keeps_the_database()
    {
        var a = SavedObjectScopes.FromConnectionString(BifrostDbProvider.PostgreSql, "Host=h;Database=shop;Username=app;Password=one");
        var b = SavedObjectScopes.FromConnectionString(BifrostDbProvider.PostgreSql, "Database=shop;Host=h;Username=reader;Password=two");
        var other = SavedObjectScopes.FromConnectionString(BifrostDbProvider.PostgreSql, "Host=h;Database=crm;Username=app;Password=one");
        a.Should().Be(b);
        a.Should().NotBe(other);
        a.Should().NotContain("one").And.NotContain("app");
    }

    [Fact]
    public void A_vault_scope_names_the_entry_endpoint_so_a_tunnel_port_does_not_change_it()
    {
        SavedObjectScopes.Vault("postgres", "db.internal", 5432, "shop", "bastion", 22)
            .Should().Be(SavedObjectScopes.Vault("Postgres", "DB.internal", 5432, "shop", "bastion", 22));
        SavedObjectScopes.Vault("postgres", "db.internal", 5432, "shop", "bastion", 22)
            .Should().NotBe(SavedObjectScopes.Vault("postgres", "db.internal", 5432, "shop", null, null));
    }
}
