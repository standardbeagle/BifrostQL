using BifrostQL.Core.Model;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <c>retain</c> purges rows that are already soft-deleted, and an approved delete is a soft delete, so on a
/// gated table no row could ever go. The combination is refused when the model loads. <c>ttl</c> is not.
/// </summary>
public sealed class RetentionApprovalConfigTests : IAsyncLifetime
{
    private const string Gate = "approval: enabled; approver-role: manager";
    private const string Retain = "soft-delete: deleted_at; soft-delete-hard-role: purge_admin; retain: 30d";
    private const string Ttl = "ttl: 1d after created_at";

    private readonly string _connString = $"Data Source=bifrost_retention_approval_{Guid.NewGuid():N};Mode=Memory;Cache=Shared";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(_connString);
        await _keepAlive.OpenAsync();
        await using var cmd = new SqliteCommand(
            "CREATE TABLE notes (id INTEGER PRIMARY KEY, title TEXT NOT NULL, created_at DATETIME NOT NULL, deleted_at DATETIME NULL)", _keepAlive);
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    [Theory]
    [InlineData(Retain)]
    [InlineData(Retain + "; " + Ttl)]
    [InlineData("visibility: hidden; " + Retain)]
    public async Task AGatedTable_CannotBePurgedByRetain(string retention)
    {
        var load = () => LoadAsync($"main.notes {{ {Gate}; {retention} }}");

        (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should()
            .Contain("main.notes").And.Contain("cannot be combined with 'approval'");
    }

    [Theory]
    [InlineData(Gate + "; " + Ttl)]
    [InlineData(Gate)]
    [InlineData(Retain)]
    public async Task Ttl_OrEitherAlone_Loads(string rules)
    {
        var load = () => LoadAsync($"main.notes {{ {rules} }}");

        await load.Should().NotThrowAsync();
    }

    private Task<IDbModel> LoadAsync(string rule)
        => new DbModelLoader(new SqliteDbConnFactory(_connString), new MetadataLoader(new[] { rule })).LoadAsync();
}
