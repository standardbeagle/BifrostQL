using BifrostQL.Core.AppMetadata;
using BifrostQL.SqlServer;
using FluentAssertions;
using Microsoft.Data.SqlClient;

namespace BifrostQL.Integration.Test;

/// <summary>
/// The app-metadata overlay read from rows of a SQL Server table: a row that cannot be read costs
/// its own entry and no other.
/// </summary>
public sealed class DatabaseAppMetadataSourceTests
{
    [Fact]
    public async Task An_unreadable_row_leaves_the_other_entries_loaded()
    {
        Assert.SkipUnless(TestDatabases.IsConfigured(TestEngine.SqlServer), TestDatabases.NotConfiguredReason(TestEngine.SqlServer));
        await using var db = await TestDatabases.CreateAsync(TestEngine.SqlServer, "app metadata rows");
        await using (var conn = new SqlConnection(db.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = new SqlCommand(
                """
                CREATE TABLE dbo._bifrost_app_metadata (table_name NVARCHAR(256) NULL, metadata NVARCHAR(MAX) NULL);
                INSERT INTO dbo._bifrost_app_metadata VALUES
                    (N'dbo.broken', N'{bad'),
                    (N'dbo.empty', N''),
                    (N'dbo.nothing', N'null'),
                    (N'dbo.wrong_kind', N'{"relationships":{"r":{"kind":"lookup"}}}'),
                    (NULL, N'{"label":"Nameless"}'),
                    (N'dbo.unset', NULL),
                    (N'dbo.members', N'{"label":"Members"}');
                """, conn);
            await cmd.ExecuteNonQueryAsync();
        }

        var overlay = await new AppMetadataLoader(new DatabaseAppMetadataSource(db.ConnectionString)).LoadAsync();

        overlay.Entities.Keys.Should().Equal("dbo.members");
        overlay.Entities["dbo.members"].Label.Should().Be("Members");
    }
}
