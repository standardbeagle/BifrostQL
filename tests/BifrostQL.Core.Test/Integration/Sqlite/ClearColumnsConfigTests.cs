using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Retention;
using BifrostQL.Model;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Sqlite;

/// <summary>
/// <c>clear-columns</c> / <c>clear-after</c> at model load, against a schema the database reports:
/// each refusal is a configuration that would otherwise load and then clear nothing, fail on every
/// row, or change what another rule of the table decides.
/// </summary>
public sealed class ClearColumnsConfigTests : IAsyncLifetime
{
    private const string ConnString = "Data Source=bifrost_clear_columns_config;Mode=Memory;Cache=Shared";
    private const string Clear = "clear-columns: name, email; clear-after: 30d after closed_at";
    private SqliteConnection _keepAlive = null!;

    public async ValueTask InitializeAsync()
    {
        _keepAlive = new SqliteConnection(ConnString);
        await _keepAlive.OpenAsync();
        await using var cmd = _keepAlive.CreateCommand();
        cmd.CommandText =
            """
            CREATE TABLE regions (id INTEGER PRIMARY KEY, label TEXT NULL);
            CREATE TABLE customers (
                id         INTEGER PRIMARY KEY,
                region_id  INTEGER NULL REFERENCES regions(id),
                tenant_id  INTEGER NULL,
                name       TEXT NOT NULL,
                email      TEXT NULL,
                code       TEXT NOT NULL UNIQUE,
                nickname   TEXT NULL UNIQUE,
                badge      TEXT NOT NULL,
                level      TEXT NOT NULL,
                score      INTEGER NOT NULL,
                secret     TEXT NULL,
                secret_bi  TEXT NULL,
                upper_name TEXT GENERATED ALWAYS AS (upper(name)) VIRTUAL,
                version    INTEGER NULL,
                status     TEXT NULL,
                owner      TEXT NULL,
                changed_by TEXT NOT NULL,
                deleted_at DATETIME NULL,
                closed_at  DATETIME NULL
            );
            CREATE UNIQUE INDEX customers_badge ON customers (badge) WHERE badge <> 'none';
            CREATE TABLE notes (
                id             INTEGER PRIMARY KEY,
                customer_email TEXT NULL REFERENCES customers(nickname)
            );
            CREATE TABLE loose (name TEXT NULL, closed_at DATETIME NULL);
            """;
        await cmd.ExecuteNonQueryAsync();
    }

    public async ValueTask DisposeAsync() => await _keepAlive.DisposeAsync();

    private static Task<IDbModel> LoadAsync(params string[] rules)
        => new DbModelLoader(new SqliteDbConnFactory(ConnString), new MetadataLoader(rules)).LoadAsync();

    [Fact]
    public async Task BothKeys_Load_InDatabaseCasing_WithoutDuplicates()
    {
        var model = await LoadAsync("*.customers { clear-columns: Name, email , NAME; clear-after: 12h after CLOSED_AT }");

        var config = RetentionConfig.FromTable(model.GetTableFromDbName("customers"));

        config.ClearsFields.Should().BeTrue();
        config.HasRetention.Should().BeTrue();
        config.ClearColumns.Should().Equal("name", "email");
        config.ClearWindow.Should().Be(TimeSpan.FromHours(12));
        config.ClearAnchorColumn.Should().Be("closed_at");
        config.PurgesSoftDeleted.Should().BeFalse();
        config.ExpiresLiveRows.Should().BeFalse();
    }

    [Theory]
    [InlineData("clear-columns: name", "clear-after")]
    [InlineData("clear-after: 30d after closed_at", "clear-columns")]
    [InlineData("clear-columns: ; clear-after: 30d after closed_at", "clear-columns")]
    [InlineData("clear-columns: name; clear-after: 30d", "after <column>")]
    [InlineData("clear-columns: name; clear-after: 30m after closed_at", "not a recognized unit")]
    [InlineData("clear-columns: name; clear-after: 30d after nope", "does not exist")]
    [InlineData("clear-columns: name; clear-after: 30d after level", "timestamp type")]
    [InlineData("clear-columns: nope; clear-after: 30d after closed_at", "does not exist on the table")]
    [InlineData("clear-columns: name,,email; clear-after: 30d after closed_at", "does not exist on the table")]
    [InlineData("clear-columns: id; clear-after: 30d after closed_at", "primary key")]
    [InlineData("clear-columns: closed_at; clear-after: 30d after closed_at", "counts from")]
    [InlineData("clear-columns: upper_name; clear-after: 30d after closed_at", "the database fills")]
    [InlineData("clear-columns: score; clear-after: 30d after closed_at", "neither null nor empty text")]
    [InlineData("clear-columns: region_id; clear-after: 30d after closed_at", "part of a foreign key")]
    [InlineData("clear-columns: nickname; clear-after: 30d after closed_at", "another table refers")]
    [InlineData("clear-columns: code; clear-after: 30d after closed_at", "must be unique")]
    [InlineData("clear-columns: badge; clear-after: 30d after closed_at", "must be unique")]
    [InlineData(Clear + "; approval: enabled; approver-role: boss", "cannot be combined with 'approval'")]
    [InlineData("tenant-filter: tenant_id; clear-columns: tenant_id; clear-after: 30d after closed_at", "'tenant-filter' reads")]
    [InlineData("soft-delete: deleted_at; clear-columns: deleted_at; clear-after: 30d after closed_at", "'soft-delete' reads")]
    [InlineData("concurrency-token: version; clear-columns: version; clear-after: 30d after closed_at", "'concurrency-token' reads")]
    [InlineData("auto-filter: owner:user_id; clear-columns: owner; clear-after: 30d after closed_at", "'auto-filter' reads")]
    [InlineData("policy-actions: read,update; policy-row-scope: owner = {user_id}; clear-columns: owner; clear-after: 30d after closed_at", "'policy-row-scope' reads")]
    [InlineData("policy-actions: read,update; policy-write-scope: owner = {user_id}; clear-columns: owner; clear-after: 30d after closed_at", "'policy-write-scope' reads")]
    [InlineData("policy-write-when: status <> 'done'; policy-write-when-code: DONE; clear-columns: status; clear-after: 30d after closed_at", "'policy-write-when' reads")]
    [InlineData("state-column: status; states: open,done; initial-state: open; transitions: open->done; clear-columns: status; clear-after: 30d after closed_at", "'state-column' reads")]
    [InlineData("ttl: 90d after deleted_at; clear-columns: deleted_at; clear-after: 30d after closed_at", "'ttl' reads")]
    public async Task ADeclarationThatCannotClear_RefusesLoad(string declaration, string because)
    {
        var load = () => LoadAsync($"*.customers {{ {declaration} }}");

        (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain(because).And.Contain("customers");
    }

    [Theory]
    [InlineData("*.customers.level { enum-values: gold,silver }", "level", "none of them")]
    [InlineData("*.customers.owner { populate: created-by }", "owner", "'populate' reads")]
    [InlineData("*.customers.secret { encrypt: aes-gcm; key-ref: k1; blind-index: secret_bi }", "secret_bi", "name that one")]
    public async Task AColumnItsOwnRulesRead_RefusesLoad(string columnRule, string column, string because)
    {
        var load = () => LoadAsync(
            ":root { user-audit-key: user_id }",
            columnRule, $"*.customers {{ clear-columns: {column}; clear-after: 30d after closed_at }}");

        (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(because);
    }

    [Fact]
    public async Task ANotNullUpdatedByColumn_RefusesLoad_BecauseNoUserMakesTheClear()
    {
        var load = () => LoadAsync(
            ":root { user-audit-key: user_id }", "*.customers.changed_by { populate: updated-by }", $"*.customers {{ {Clear} }}");

        (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message
            .Should().Contain("changed_by").And.Contain("an update that no user makes");
    }

    [Fact]
    public async Task ATableWithoutAPrimaryKey_RefusesLoad()
    {
        var load = () => LoadAsync("*.loose { clear-columns: name; clear-after: 30d after closed_at }");

        (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain("primary key");
    }

    [Theory]
    [InlineData("customers", "region_id", "part of a foreign key")]
    [InlineData("regions", "region_id", "part of a foreign key")]
    [InlineData("customers", "nickname", "foreign key of another table")]
    [InlineData("notes", "nickname", "foreign key of another table")]
    public async Task AKeyToOrFromAHiddenTable_IsAKeyToo(string hidden, string column, string because)
    {
        var load = () => LoadAsync($"*.{hidden} {{ visibility: hidden }}", $"*.customers {{ clear-columns: {column}; clear-after: 30d after closed_at }}");

        (await load.Should().ThrowAsync<InvalidOperationException>()).Which.Message.Should().Contain(because);
    }

    // The control for every refusal above: the same table with nothing wrong loads beside other rules.
    [Theory]
    [InlineData(Clear)]
    [InlineData("tenant-filter: tenant_id; soft-delete: deleted_at; concurrency-token: version; " + Clear)]
    [InlineData("soft-delete: deleted_at; soft-delete-hard-role: purger; retain: 90d; ttl: 365d after closed_at; " + Clear)]
    [InlineData("clear-columns: secret; clear-after: 30d after closed_at")]
    public async Task ADeclarationThatCanClear_Loads(string declaration)
    {
        var load = () => LoadAsync($"*.customers {{ {declaration} }}");

        await load.Should().NotThrowAsync();
    }
}
