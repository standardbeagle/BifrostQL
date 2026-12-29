using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;
using BifrostQL.Integration.Test.Infrastructure;
using BifrostQL.Model;
using BifrostQL.MySql;
using FluentAssertions;
using MySqlConnector;

namespace BifrostQL.Integration.Test.SchemaLoading;

/// <summary>
/// H-54: a MySQL <c>ENUM(...)</c> column reported <c>enumValues: null</c>, so the editor's form gave
/// it a free-text box. Its members are only in <c>COLUMN_TYPE</c>; the reader passes it on and
/// <see cref="ColumnDto.ParseEnumColumnType"/> reads it, quotes, commas and spaces included.
/// </summary>
public sealed class MySqlNativeEnumSchemaTests : IAsyncLifetime
{
    private TestDatabase? _db;
    private IDbModel? _model;

    public async ValueTask InitializeAsync()
    {
        if (!TestDatabases.IsConfigured(TestEngine.MySql))
            return;
        _db = await TestDatabases.CreateAsync(TestEngine.MySql, "native_enum");
        await using (var conn = new MySqlConnection(_db.ConnectionString))
        {
            await conn.OpenAsync();
            await using var cmd = conn.CreateCommand();
            cmd.CommandText =
                "CREATE TABLE Orders (" +
                " Id INT PRIMARY KEY," +
                " Status ENUM('pending', 'it''s shipped', 'a, b', ' lead') NOT NULL," +
                " Path ENUM('C:\\\\temp', 'x') NULL," +
                " Tags SET('red', 'blue') NULL," +
                " Overridden ENUM('one', 'two', 'three') NULL," +
                " Note VARCHAR(20) NULL)";
            await cmd.ExecuteNonQueryAsync();
        }
        var loader = new DbModelLoader(new MySqlDbConnFactory(_db.ConnectionString),
            new MetadataLoader(new[] { "*.Orders.Overridden { enum-values: one, three }" }));
        _model = await loader.LoadAsync();
    }

    public async ValueTask DisposeAsync()
    {
        if (_db is not null) await _db.DisposeAsync();
    }

    private ColumnDto Column(string name)
        => _model!.Tables.Single(t => t.DbName.Equals("Orders", StringComparison.OrdinalIgnoreCase)).Columns
            .Single(c => c.ColumnName == name);

    [Fact]
    public void An_enum_column_publishes_its_members_in_declared_order()
    {
        Assert.SkipWhen(_model is null, TestDatabases.NotConfiguredReason(TestEngine.MySql));

        ValidationRules.ForColumn(Column("Status")).EnumValues.Should().Equal("pending", "it's shipped", "a, b", " lead");
        ValidationRules.ForColumn(Column("Path")).EnumValues.Should().Equal("C:\\temp", "x");
    }

    [Fact]
    public void A_set_column_and_a_text_column_publish_no_values()
    {
        Assert.SkipWhen(_model is null, TestDatabases.NotConfiguredReason(TestEngine.MySql));

        ValidationRules.ForColumn(Column("Tags")).EnumValues.Should().BeNull("a SET holds several members, not one");
        ValidationRules.ForColumn(Column("Note")).EnumValues.Should().BeNull();
    }

    [Fact]
    public void An_enum_values_rule_wins_over_the_native_members()
    {
        Assert.SkipWhen(_model is null, TestDatabases.NotConfiguredReason(TestEngine.MySql));

        ValidationRules.ForColumn(Column("Overridden")).EnumValues.Should().Equal("one", "three");
        Column("Overridden").NativeEnumValues.Should().Equal("one", "two", "three");
    }
}
