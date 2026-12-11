using System.Data;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Validation;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Model;

/// <summary>
/// H-54: a native enum column (a PostgreSQL enum type, a MySQL <c>ENUM(...)</c>) published no
/// <c>enumValues</c>, so forms rendered it as free text. The readers pass the values on
/// (<c>ENUM_VALUES</c>, <c>ENUM_COLUMN_TYPE</c>), <see cref="ColumnDto.NativeEnumValues"/> keeps
/// them, and <see cref="ValidationRules.ForColumn"/> publishes them unless a rule says otherwise.
/// </summary>
public sealed class ColumnDtoNativeEnumTests
{
    [Theory]
    [InlineData("enum('a','b')", new[] { "a", "b" })]
    [InlineData("ENUM('it''s','x')", new[] { "it's", "x" })]
    [InlineData("enum('a, b',' lead','')", new[] { "a, b", " lead", "" })]
    [InlineData("enum('one')", new[] { "one" })]
    // COLUMN_TYPE escapes a backslash in a member (MySQL prints ENUM('C:\\temp') as 'C:\\temp',
    // the member being C:\temp), and a newline as \n.
    [InlineData(@"enum('C:\\temp','x')", new[] { @"C:\temp", "x" })]
    [InlineData(@"enum('a\nb','it\'s')", new[] { "a\nb", "it's" })]
    public void An_enum_column_type_parses_to_its_members(string columnType, string[] expected)
        => ColumnDto.ParseEnumColumnType(columnType).Should().Equal(expected);

    [Theory]
    [InlineData(null)]
    [InlineData("set('a','b')")]
    [InlineData("varchar(20)")]
    [InlineData("enum('a'")]
    [InlineData("enum('a' 'b')")]
    [InlineData("enum(a,b)")]
    [InlineData("enum()")]
    [InlineData(@"enum('a\')")]
    public void Anything_else_parses_to_nothing(string? columnType)
        => ColumnDto.ParseEnumColumnType(columnType).Should().BeNull();

    [Fact]
    public void A_postgres_label_array_is_read_in_order()
    {
        var column = ColumnDto.FromReader(Row(("ENUM_VALUES", typeof(string[]), new[] { "sad", "meh", "ok" })), new());

        column.NativeEnumValues.Should().Equal("sad", "meh", "ok");
        ValidationRules.ForColumn(column).EnumValues.Should().Equal("sad", "meh", "ok");
    }

    [Fact]
    public void A_mysql_column_type_is_read()
    {
        var column = ColumnDto.FromReader(Row(("ENUM_COLUMN_TYPE", typeof(string), "enum('open','closed')")), new());

        ValidationRules.ForColumn(column).EnumValues.Should().Equal("open", "closed");
    }

    [Fact]
    public void A_column_without_either_has_no_values()
    {
        var column = ColumnDto.FromReader(Row(("ENUM_VALUES", typeof(string[]), DBNull.Value), ("ENUM_COLUMN_TYPE", typeof(string), DBNull.Value)), new());

        column.NativeEnumValues.Should().BeNull();
        ValidationRules.ForColumn(column).EnumValues.Should().BeNull();
    }

    [Fact]
    public void An_enum_values_rule_wins_and_labels_pair_with_the_native_values()
    {
        var column = ColumnDto.FromReader(Row(("ENUM_COLUMN_TYPE", typeof(string), "enum('open','closed')")), new());
        column.Metadata[MetadataKeys.Enum.Values] = "closed";
        ValidationRules.ForColumn(column).EnumValues.Should().Equal("closed");

        var labelled = ColumnDto.FromReader(Row(("ENUM_COLUMN_TYPE", typeof(string), "enum('open','closed')")), new());
        labelled.Metadata[MetadataKeys.Enum.Labels] = "Open, Closed";
        ValidationRules.ForColumn(labelled).EnumLabels.Should().Equal("Open", "Closed");
    }

    private static IDataReader Row(params (string Name, Type Type, object Value)[] extra)
    {
        var table = new DataTable();
        foreach (var name in new[] { "TABLE_CATALOG", "TABLE_SCHEMA", "TABLE_NAME", "COLUMN_NAME", "DATA_TYPE", "IS_NULLABLE" })
            table.Columns.Add(name, typeof(string));
        foreach (var name in new[] { "CHARACTER_MAXIMUM_LENGTH", "NUMERIC_PRECISION", "NUMERIC_SCALE" })
            table.Columns.Add(name, typeof(long));
        foreach (var name in new[] { "ORDINAL_POSITION", "IS_IDENTITY", "IS_COMPUTED", "HAS_DEFAULT" })
            table.Columns.Add(name, typeof(int));
        foreach (var (name, type, _) in extra)
            table.Columns.Add(name, type);

        var row = table.NewRow();
        row["TABLE_CATALOG"] = "db";
        row["TABLE_SCHEMA"] = "public";
        row["TABLE_NAME"] = "orders";
        row["COLUMN_NAME"] = "status";
        row["DATA_TYPE"] = "USER-DEFINED";
        row["IS_NULLABLE"] = "NO";
        row["CHARACTER_MAXIMUM_LENGTH"] = DBNull.Value;
        row["NUMERIC_PRECISION"] = DBNull.Value;
        row["NUMERIC_SCALE"] = DBNull.Value;
        row["ORDINAL_POSITION"] = 1;
        row["IS_IDENTITY"] = 0;
        row["IS_COMPUTED"] = 0;
        row["HAS_DEFAULT"] = 0;
        foreach (var (name, _, value) in extra)
            row[name] = value;
        table.Rows.Add(row);

        var reader = table.CreateDataReader();
        reader.Read().Should().BeTrue();
        return reader;
    }
}
