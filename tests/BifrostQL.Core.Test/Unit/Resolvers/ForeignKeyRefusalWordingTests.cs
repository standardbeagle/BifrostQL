using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;
using FluentAssertions;
using Xunit;

namespace BifrostQL.Core.Test.Resolvers;

/// <summary>
/// UI review R1-21: a foreign-key refusal read "This change breaks the link between orders and
/// customers: each orders record's customer_id must match an existing customers record." for a
/// refused delete as much as for a missing parent: raw names, broken grammar, and the wrong
/// sentence for the delete. The default answer now uses the editor's labels and the side the
/// driver reports.
/// </summary>
public sealed class ForeignKeyRefusalWordingTests
{
    private sealed class FakeDbException(string message, string? sqlState) : DbException(message)
    {
        public override string? SqlState => sqlState;
    }

    private static IDbModel Model(string? customerIdLabel = null) => DbModelTestFixture.Create()
        .WithTable("customers", t => t.WithSchema("public").WithPrimaryKey("id"))
        .WithTable("order_lines", t =>
        {
            t.WithSchema("public").WithPrimaryKey("id").WithColumn("customer_id", "int");
            if (customerIdLabel is not null)
                t.WithColumnMetadata("customer_id", MetadataKeys.Ui.Label, customerIdLabel);
        })
        .WithForeignKey("order_lines_customer_fk", "public", "order_lines", new[] { "customer_id" }, "public", "customers", new[] { "id" })
        .Build();

    private static BifrostExecutionError Postgres(string text)
    {
        var driver = new FakeDbException("23503: " + text, "23503");
        driver.Data["MessageText"] = text;
        driver.Data["ConstraintName"] = "order_lines_customer_fk";
        driver.Data["SchemaName"] = "public";
        driver.Data["TableName"] = "order_lines";
        return BifrostExecutionError.FromDatabaseException(driver);
    }

    private static BifrostExecutionError Answer(BifrostExecutionError raised, IDbModel model)
        => DatabaseErrorMapping.Apply(raised, services: null, model, new Dictionary<string, object?>());

    [Fact]
    public void ADeleteOfAReferencedRow_SaysWhatStillReferencesIt()
    {
        var answer = Answer(Postgres("update or delete on table \"customers\" violates foreign key constraint \"order_lines_customer_fk\" on table \"order_lines\""), Model());

        answer.Message.Should().Be("This Customers record is still referenced by Order Lines (Customer ID). Delete or reassign those Order Lines first.");
        answer.Columns.Should().Equal("customer_id");
        answer.ErrorCode.Should().Be(BifrostExecutionError.ForeignKeyViolationCode);
    }

    [Fact]
    public void AWriteNamingAMissingRow_NamesTheField()
    {
        var answer = Answer(Postgres("insert or update on table \"order_lines\" violates foreign key constraint \"order_lines_customer_fk\""), Model());

        answer.Message.Should().Be("Customer ID must match an existing Customers record.");
        answer.Columns.Should().Equal("customer_id");
    }

    [Fact]
    public void AnUnknownSide_NamesBothTables_InLabels()
    {
        var answer = Answer(Postgres("viola la llave foránea"), Model());

        answer.Message.Should().Be("This change breaks the link between Order Lines and Customers: Customer ID on Order Lines must match an existing Customers record.");
        answer.Message.Should().NotContain("order_lines").And.NotContain("customer_id");
    }

    [Fact]
    public void AColumnLabel_IsTheNameUsed()
    {
        var answer = Answer(Postgres("insert or update on table \"order_lines\" violates foreign key constraint \"order_lines_customer_fk\""), Model("Buyer"));

        answer.Message.Should().Be("Buyer must match an existing Customers record.");
        answer.Columns.Should().Equal(new[] { "customer_id" }, "the field name stays the GraphQL name a form keys on");
    }

    // The same cases as @bifrostql/react's display-names.test.ts.
    [Theory]
    // H-26: initialisms in capitals, digits their own word, in step with the client.
    [InlineData("customer_id", "Customer ID")]
    [InlineData("customerId", "Customer ID")]
    [InlineData("CustomerID", "Customer ID")]
    [InlineData("dbo.customer_id", "Customer ID")]
    [InlineData("HTTPStatus", "HTTP Status")]
    [InlineData("order-lines", "Order Lines")]
    [InlineData("external_guid", "External GUID")]
    [InlineData("api_url", "API URL")]
    [InlineData("client_ipv4", "Client IPv4")]
    [InlineData("order_ids", "Order IDs")]
    [InlineData("Wide001", "Wide 001")]
    [InlineData("address2_line", "Address 2 Line")]
    [InlineData("ORDER_DATE", "Order Date")]
    public void Humanize_MatchesTheClients(string name, string label)
        => DisplayNames.Humanize(name).Should().Be(label);
}
