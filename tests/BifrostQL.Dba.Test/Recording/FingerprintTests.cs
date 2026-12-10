using BifrostQL.Core.Model;
using BifrostQL.Dba.Recording;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Dba.Test.Recording;

/// <summary>
/// One statement, one fingerprint, however it was sent: BifrostQL's <c>@p0</c>, Postgres' <c>$1</c>,
/// MySQL's inlined literal, a SQL Server <c>sp_executesql</c> wrapper, other spacing, comments and
/// identifier quoting. Different statements stay apart.
/// </summary>
public sealed class FingerprintTests
{
    [Theory]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "SELECT id FROM orders WHERE customer_id = $1")]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "select  id\n  from orders where customer_id=42")]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "SELECT [id] FROM [orders] WHERE [customer_id] = ?")]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "SELECT \"id\" FROM \"orders\" WHERE \"customer_id\" = 7")]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "SELECT `id` FROM `orders` WHERE `customer_id` = 7;")]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "/* dba-rec-1 */ SELECT id FROM orders -- trailing\n WHERE customer_id = 1")]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "exec sp_executesql N'SELECT id FROM orders WHERE customer_id = @p0',N'@p0 int',@p0=5")]
    [InlineData("SELECT * FROM t WHERE n = N'x'", "SELECT * FROM t WHERE n = 'it''s'")]
    [InlineData("SELECT * FROM t WHERE id IN (1, 2, 3)", "SELECT * FROM t WHERE id IN (@a)")]
    [InlineData("INSERT INTO t VALUES (1, 'a'), (2, 'b')", "INSERT INTO t VALUES (?, ?)")]
    [InlineData("SELECT 1.5e3, 0x1F, $tag$x;y$tag$", "SELECT ?, ?, ?")]
    public void Equivalent_texts_share_a_fingerprint(string a, string b)
    {
        DbaFingerprint.Of(a).Should().Be(DbaFingerprint.Of(b), $"'{DbaFingerprint.Normalize(a)}' vs '{DbaFingerprint.Normalize(b)}'");
    }

    [Theory]
    [InlineData("SELECT id FROM orders WHERE customer_id = @p0", "SELECT id FROM orders WHERE status = @p0")]
    [InlineData("SELECT id FROM orders", "SELECT id FROM order_lines")]
    [InlineData("SELECT @@version", "SELECT ?")]
    [InlineData("SELECT col1 FROM t", "SELECT col? FROM t")]
    public void Different_statements_keep_different_fingerprints(string a, string b)
    {
        DbaFingerprint.Of(a).Should().NotBe(DbaFingerprint.Of(b), $"'{DbaFingerprint.Normalize(a)}' vs '{DbaFingerprint.Normalize(b)}'");
    }

    [Fact]
    public void A_fingerprint_is_f_colon_and_16_hex()
    {
        DbaFingerprint.Of("SELECT 1").Should().MatchRegex("^f:[0-9a-f]{16}$");
    }

    [Fact]
    public void A_batch_is_matched_by_itself_and_by_each_statement()
    {
        const string batch = "SELECT a FROM t WHERE id = @p0;\r\nSELECT COUNT(*) FROM t";
        var all = DbaFingerprint.OfBatch(batch, BifrostDbProvider.PostgreSql);
        all.Should().HaveCount(3);
        all[0].Should().Be(DbaFingerprint.Of(batch));
        all.Should().Contain(DbaFingerprint.Of("SELECT a FROM t WHERE id = $1"));
        all.Should().Contain(DbaFingerprint.Of("select count(*) from t"));
    }

    [Fact]
    public void Unwrap_returns_the_statement_inside_sp_executesql()
    {
        DbaFingerprint.Unwrap("exec sp_executesql N'SELECT ''a'' FROM t WHERE x = @p0',N'@p0 int',@p0=1")
            .Should().Be("SELECT 'a' FROM t WHERE x = @p0");
        DbaFingerprint.Unwrap("SELECT 1").Should().Be("SELECT 1");
    }
}
