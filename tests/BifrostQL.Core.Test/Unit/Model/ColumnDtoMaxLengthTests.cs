using System.Data;
using BifrostQL.Core.Model;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Unit.Model;

/// <summary>
/// SQL Server's catalog reports a MAX type by its bare name (<c>varbinary</c>,
/// <c>nvarchar</c>) with CHARACTER_MAXIMUM_LENGTH -1, which
/// <see cref="ColumnDto.CharacterMaxLength"/> keeps as null. The MAX has to survive the read
/// (<see cref="ColumnDto.IsMaxLength"/>, <see cref="ColumnDto.DeclaredDataType"/>): without it a
/// VARBINARY(MAX) column was not a large value (T-06), and generated DDL wrote
/// <c>nvarchar</c>, which SQL Server reads as <c>nvarchar(1)</c>.
/// </summary>
public sealed class ColumnDtoMaxLengthTests
{
    [Theory]
    [InlineData("varbinary", -1L, true, "varbinary(max)")]
    [InlineData("nvarchar", -1L, true, "nvarchar(max)")]
    [InlineData("varchar", -1L, true, "varchar(max)")]
    // xml also reports -1 but is never declared with a length.
    [InlineData("xml", -1L, false, "xml")]
    [InlineData("varbinary", 16L, false, "varbinary")]
    [InlineData("image", 2147483647L, false, "image")]
    [InlineData("int", null, false, "int")]
    public void FromReader_keeps_the_max_of_a_max_type(string dataType, long? length, bool isMax, string declared)
    {
        var dto = ColumnDto.FromReader(Row(dataType, length), new());

        dto.IsMaxLength.Should().Be(isMax);
        dto.DeclaredDataType.Should().Be(declared);
        dto.DataType.Should().Be(dataType, "SQL rendering and type mapping keep the bare name");
    }

    [Fact]
    public void Render_writes_max_length_and_precision()
    {
        DeclaredTypeFacts.Render(Column("nvarchar", isMax: true)).Should().Be("nvarchar(max)");
        DeclaredTypeFacts.Render(Column("varbinary", isMax: true)).Should().Be("varbinary(max)");
        DeclaredTypeFacts.Render(Column("varbinary", length: 16)).Should().Be("varbinary(16)");
        DeclaredTypeFacts.Render(Column("varchar", length: 80)).Should().Be("varchar(80)");
        DeclaredTypeFacts.Render(Column("decimal", precision: 18, scale: 2)).Should().Be("decimal(18,2)");
        DeclaredTypeFacts.Render(Column("VARCHAR(40)", length: 40)).Should().Be("VARCHAR(40)");
        DeclaredTypeFacts.Render(Column("image")).Should().Be("image");
    }

    private static ColumnDto Column(string dataType, int? length = null, bool isMax = false, int? precision = null, int? scale = null) => new()
    {
        ColumnName = "c",
        DataType = dataType,
        CharacterMaxLength = length,
        IsMaxLength = isMax,
        NumericPrecision = precision,
        NumericScale = scale,
    };

    private static IDataReader Row(string dataType, long? length)
    {
        var table = new DataTable();
        foreach (var name in new[] { "TABLE_CATALOG", "TABLE_SCHEMA", "TABLE_NAME", "COLUMN_NAME", "DATA_TYPE", "IS_NULLABLE" })
            table.Columns.Add(name, typeof(string));
        foreach (var name in new[] { "CHARACTER_MAXIMUM_LENGTH", "NUMERIC_PRECISION", "NUMERIC_SCALE" })
            table.Columns.Add(name, typeof(long));
        foreach (var name in new[] { "ORDINAL_POSITION", "IS_IDENTITY", "IS_COMPUTED", "HAS_DEFAULT" })
            table.Columns.Add(name, typeof(int));

        var row = table.NewRow();
        row["TABLE_CATALOG"] = "db";
        row["TABLE_SCHEMA"] = "catalog";
        row["TABLE_NAME"] = "ProductMedia";
        row["COLUMN_NAME"] = "Content";
        row["DATA_TYPE"] = dataType;
        row["IS_NULLABLE"] = "NO";
        row["CHARACTER_MAXIMUM_LENGTH"] = length.HasValue ? length.Value : DBNull.Value;
        row["NUMERIC_PRECISION"] = DBNull.Value;
        row["NUMERIC_SCALE"] = DBNull.Value;
        row["ORDINAL_POSITION"] = 1;
        row["IS_IDENTITY"] = 0;
        row["IS_COMPUTED"] = 0;
        row["HAS_DEFAULT"] = 0;
        table.Rows.Add(row);

        var reader = table.CreateDataReader();
        reader.Read().Should().BeTrue();
        return reader;
    }
}
