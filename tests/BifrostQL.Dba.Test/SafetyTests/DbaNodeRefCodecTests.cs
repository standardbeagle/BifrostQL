using BifrostQL.Core.Model;
using BifrostQL.Dba.Contracts;
using BifrostQL.Dba.Safety;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.SafetyTests;

/// <summary>
/// Node refs are client-held handles to catalog objects (spec 3.3). The codec accepts only its
/// own grammar, so a tampered id can never carry a name or a SQL fragment into a resolver.
/// </summary>
public sealed class DbaNodeRefCodecTests
{
    [Fact]
    public void A_built_id_round_trips_with_its_numbers_and_names()
    {
        var mssql = DbaNodeRefCodec.For(BifrostDbProvider.SqlServer).Number('d', 5).Number('o', 1234567).Number('i', 2).Number('p', 3).Build();
        mssql.Should().Be("mssql:d5:o1234567:i2:p3");
        var parsed = DbaNodeRefCodec.Parse(mssql, BifrostDbProvider.SqlServer);
        parsed.Number('o').Should().Be(1234567);
        parsed.Number('p').Should().Be(3);

        var pg = DbaNodeRefCodec.For(BifrostDbProvider.PostgreSql).Number('d', 16384).Number('r', 4_000_000_000).Build();
        DbaNodeRefCodec.Parse(pg, BifrostDbProvider.PostgreSql).Number('r').Should().Be(4_000_000_000, "Postgres oids are unsigned 32-bit");

        // A name with every quoting character survives as data, never as id syntax.
        const string hostile = "t]`\";--\n:x";
        var mysql = DbaNodeRefCodec.For(BifrostDbProvider.MySql).Name('s', "shop").Name('t', hostile).Build();
        mysql.Should().MatchRegex("^mysql:s[A-Za-z0-9_-]+:t[A-Za-z0-9_-]+$");
        var back = DbaNodeRefCodec.Parse(mysql, BifrostDbProvider.MySql);
        back.Name('s').Should().Be("shop");
        back.Name('t').Should().Be(hostile);
    }

    [Fact]
    public void The_root_is_the_bare_engine_prefix()
    {
        DbaNodeRefCodec.Parse("sqlite", BifrostDbProvider.Sqlite).Segments.Should().BeEmpty();
    }

    [Theory]
    [InlineData("pg:d5", "another engine's prefix")]
    [InlineData("mssql:d5:d6", "a repeated tag")]
    [InlineData("mssql:x5", "a tag outside the engine's alphabet")]
    [InlineData("mssql:dfive", "a non-integer id")]
    [InlineData("mssql:d5.0", "a decimal id")]
    [InlineData("mssql:d12345678901", "an id over ten digits")]
    [InlineData("mssql:d", "a tag without a value")]
    [InlineData("mssql:d 5", "whitespace")]
    [InlineData("mssql:d５", "a non-ASCII digit")]
    [InlineData("mssql:d5:", "an empty segment")]
    [InlineData("mssql:o4294967296", "a number past uint32")]
    [InlineData("MSSQL:d5", "a prefix in the wrong case")]
    public void A_tampered_sql_server_id_is_refused(string id, string why)
    {
        var act = () => DbaNodeRefCodec.Parse(id, BifrostDbProvider.SqlServer);
        act.Should().Throw<ArgumentException>(why).WithMessage(DbaNodeRefCodec.InvalidMessage);
    }

    [Theory]
    [InlineData("mysql:sc2hvcA==", "base64 padding")]
    [InlineData("mysql:sc2hv+A", "standard base64 instead of base64url")]
    [InlineData("mysql:s%73", "a percent escape")]
    [InlineData("mysql:d5", "a numeric tag on a named engine")]
    [InlineData("mysql:sAA", "a name holding NUL")]
    [InlineData("mysql:s_w", "invalid UTF-8")]
    public void A_tampered_named_id_is_refused(string id, string why)
    {
        var act = () => DbaNodeRefCodec.Parse(id, BifrostDbProvider.MySql);
        act.Should().Throw<ArgumentException>(why).WithMessage(DbaNodeRefCodec.InvalidMessage);
    }

    [Fact]
    public void An_oversized_id_or_name_is_refused_and_never_echoed()
    {
        var longName = new string('a', DbaNodeRefCodec.MaxNameLength + 1);
        var act = () => DbaNodeRefCodec.For(BifrostDbProvider.Sqlite).Name('t', longName).Build();
        act.Should().Throw<ArgumentException>();

        var oversized = "mssql:d5" + string.Concat(Enumerable.Repeat(":o1", 400));
        var parse = () => DbaNodeRefCodec.Parse(oversized, BifrostDbProvider.SqlServer);
        parse.Should().Throw<ArgumentException>().Which.Message.Should().NotContain("o1");
    }

    [Fact]
    public void A_ref_with_an_unknown_kind_is_refused()
    {
        var act = () => DbaNodeRefCodec.Parse(new DbaNodeRef("table; DROP", "sqlite"), BifrostDbProvider.Sqlite);
        act.Should().Throw<ArgumentException>().WithMessage(DbaNodeRefCodec.InvalidMessage);
    }
}
