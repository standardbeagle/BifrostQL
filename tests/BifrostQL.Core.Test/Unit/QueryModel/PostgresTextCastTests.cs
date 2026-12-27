using BifrostQL.Ngsql;
using Xunit;

namespace BifrostQL.Core.QueryModel;

/// <summary>Which PostgreSQL columns are read as text because Npgsql cannot hand them over as a value.</summary>
public sealed class PostgresTextCastTests
{
    [Theory]
    // Apache AGE's graphid and agtype report USER-DEFINED.
    [InlineData("USER-DEFINED", null, true)]
    [InlineData("user-defined", null, true)]
    [InlineData("date", null, true)]
    [InlineData("time with time zone", null, true)]
    [InlineData("timestamp without time zone", null, true)]
    [InlineData("timestamptz", null, true)]
    [InlineData("interval", null, true)]
    [InlineData("uuid", "String", true)]
    [InlineData("inet", "String", true)]
    [InlineData("macaddr", "String", true)]
    [InlineData("bit", "String", true)]
    [InlineData("tsvector", "String", true)]
    [InlineData("text", null, false)]
    [InlineData("varchar", null, false)]
    [InlineData("integer", null, false)]
    [InlineData("jsonb", null, false)]
    // Read as its bytes and written as base64, like every engine's binary column; the cast gave \x hex.
    [InlineData("bytea", null, false)]
    [InlineData("bytea", "String", false)]
    // X-22: citext comes by its catalog name. Cast to text, `_contains` compared case-sensitively.
    [InlineData("citext", null, false)]
    [InlineData("citext", "String", false)]
    [InlineData("\"public\".\"citext\"", null, false)]
    [InlineData("\"public\".\"citext\"", "String", false)]
    [InlineData("\"extensions\".\"citext\"", null, false)]
    [InlineData("\"extensions\".\"citext\"", "String", false)]
    // Only citext: a user type named like another engine's character type has no LIKE, and an escaped
    // quote inside a name is part of that name, not a schema separator.
    [InlineData("\"public\".\"clob\"", "String", true)]
    [InlineData("\"public\".\"sysname\"", "String", true)]
    [InlineData("\"public\".\"nvarchar\"", "String", true)]
    [InlineData("\"public\".\"longtext\"", "String", true)]
    [InlineData("\"public\".\"x\"\".\"\"citext\"", "String", true)]
    [InlineData("\"public\".\"CITEXT\"", "String", true)]
    [InlineData("\"public\".\"mood\"", "String", true)]
    [InlineData("\"trading\".\"Order Side\"", "String", true)]
    public void A_type_is_read_as_text_or_not(string dataType, string? graphQlType, bool expected) =>
        Assert.Equal(expected, graphQlType is null
            ? PostgresDialect.Instance.RequiresTextCast(dataType)
            : PostgresDialect.Instance.RequiresTextCast(dataType, graphQlType));

    // format('%s', ...) and not ::text, which raises "agtype argument must resolve to a scalar value" for a map.
    [Fact]
    public void The_cast_formats_any_value() =>
        Assert.Equal("""CASE WHEN "p" IS NULL THEN NULL ELSE format('%s', "p") END""", PostgresDialect.Instance.TextCast("\"p\""));

    [Fact]
    public void A_temporal_value_is_read_as_json_writes_it() =>
        Assert.Equal("""to_jsonb("at") #>> '{}'""", PostgresDialect.Instance.TextCast("\"at\"", "timestamptz"));
}
