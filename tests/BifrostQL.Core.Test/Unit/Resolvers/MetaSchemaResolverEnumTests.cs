using System;
using System.Collections.Generic;
using System.Linq;
using System.Text.Json;
using System.Threading;
using BifrostQL.Core.Model;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Core.Resolvers;
using FluentAssertions;

namespace BifrostQL.Core.Test.Unit.Resolvers;

/// <summary>
/// Pins the enum value/label projection emitted by the _dbSchema resolver.
/// Labels map to values positionally, so model load refuses labels that do not
/// pair one-to-one with values (no values, fewer or more labels), through the
/// same parse <c>_dbSchema</c> publishes from.
/// </summary>
public sealed class MetaSchemaResolverEnumTests
{
    private static JsonElement ResolveColumn(IDbModel model, string table, string column)
    {
        var resolver = new MetaSchemaResolver(model);
        var result = resolver.ResolveAsync(new NullArgContext()).AsTask().GetAwaiter().GetResult();

        var options = new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase };
        var json = JsonSerializer.Serialize(result, options);
        using var doc = JsonDocument.Parse(json);
        return doc.RootElement.EnumerateArray()
            .First(t => t.GetProperty("graphQlName").GetString() == table)
            .GetProperty("columns").EnumerateArray()
            .First(c => c.GetProperty("dbName").GetString() == column)
            .Clone();
    }

    private static IDbModel ModelWith(string? values, string? labels)
    {
        var builder = DbModelTestFixture.Create()
            .WithTable("Widgets", t =>
            {
                t.WithPrimaryKey("Id");
                t.WithColumn("Status", "nvarchar");
                if (values != null)
                    t.WithColumnMetadata("Status", MetadataKeys.Enum.Values, values);
                if (labels != null)
                    t.WithColumnMetadata("Status", MetadataKeys.Enum.Labels, labels);
            });
        return builder.Build();
    }

    [Fact]
    public void MatchingCounts_EmitsLabels()
    {
        var column = ResolveColumn(ModelWith("a,b,c", "Alpha,Bravo,Charlie"), "Widgets", "Status");

        column.GetProperty("enumValues").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("a", "b", "c");
        column.GetProperty("enumLabels").EnumerateArray().Select(e => e.GetString())
            .Should().Equal("Alpha", "Bravo", "Charlie");
    }

    [Fact]
    public void MatchingCounts_PassModelLoad()
    {
        var act = () => ModelConfigValidator.Validate(ModelWith(" a , b ", "Alpha, Bravo"));

        act.Should().NotThrow();
    }

    [Theory]
    [InlineData(null, "Alpha,Bravo", "needs 'enum-values'")]
    [InlineData("a,b,c", "Alpha,Bravo", "2 label(s) for 3 value(s)")]
    [InlineData("a,b", "Alpha,Bravo,Charlie", "3 label(s) for 2 value(s)")]
    public void LabelsThatDoNotPairWithValues_FailModelLoad(string? values, string labels, string reason)
    {
        var act = () => ModelConfigValidator.Validate(ModelWith(values, labels));

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Widgets.Status [enum-labels]").And.Contain(reason);
    }

    [Fact]
    public void TableLevelLabelsWithoutValues_FailModelLoad()
    {
        var model = DbModelTestFixture.Create()
            .WithTable("Widgets", t => t
                .WithPrimaryKey("Id")
                .WithMetadata(MetadataKeys.Enum.Labels, "Alpha,Bravo"))
            .Build();

        var act = () => ModelConfigValidator.Validate(model);

        act.Should().Throw<InvalidOperationException>()
            .Which.Message.Should().Contain("Widgets [enum-labels]").And.Contain("needs 'enum-values'");
    }

    [Fact]
    public void MismatchedCounts_AreRefusedByTheRuntimeParseToo()
    {
        // One parser: a model that skipped load validation cannot publish shifted labels.
        var act = () => ResolveColumn(ModelWith("a,b,c", "Alpha,Bravo"), "Widgets", "Status");

        act.Should().Throw<InvalidOperationException>().WithMessage("*2 label(s) for 3 value(s)*");
    }

    [Fact]
    public void NoLabels_EmitsNullLabels()
    {
        var column = ResolveColumn(ModelWith("a,b", labels: null), "Widgets", "Status");

        column.GetProperty("enumLabels").ValueKind.Should().Be(JsonValueKind.Null);
    }

    [Fact]
    public async Task EnumForeignKey_IsNotListedAsASingleJoin()
    {
        // A foreign key to a lookup-table enum gets no navigation field (the column is the enum),
        // so singleJoins must not name one. The customer FK beside it stays listed.
        var model = DbModelTestFixture.Create()
            .WithTable("Customers", t => t
                .WithSchema("dbo")
                .WithColumn("Id", "int", isPrimaryKey: true))
            .WithTable("OrderStatus", t => t
                .WithSchema("dbo")
                .WithMetadata(MetadataKeys.Enum.Table, "Code")
                .WithColumn("Id", "int", isPrimaryKey: true)
                .WithColumn("Code", "varchar"))
            .WithTable("Orders", t => t
                .WithSchema("dbo")
                .WithColumn("Id", "int", isPrimaryKey: true)
                .WithColumn("CustomerId", "int")
                .WithColumn("StatusCode", "varchar"))
            .WithForeignKey("FK_Orders_StatusCode", "Orders", "StatusCode", "OrderStatus", "Code")
            .WithForeignKey("FK_Orders_Customer", "Orders", "CustomerId", "Customers", "Id")
            .Build();
        var key = new BifrostQL.Core.Schema.EnumTableKey("dbo", "OrderStatus");
        ((DbModel)model).EnumColumns = BifrostQL.Core.Schema.EnumColumnMap.Build(model,
            new Dictionary<BifrostQL.Core.Schema.EnumTableKey, IReadOnlyList<BifrostQL.Core.Schema.EnumValueEntry>>
            {
                [key] = BifrostQL.Core.Schema.EnumValueSanitizer.SanitizeAll(new[] { "active", "closed" }),
            },
            new Dictionary<BifrostQL.Core.Schema.EnumTableKey, string> { [key] = "Code" });

        var resolver = new MetaSchemaResolver(model);
        var result = await resolver.ResolveAsync(new NullArgContext());
        var json = JsonSerializer.Serialize(result, new JsonSerializerOptions { PropertyNamingPolicy = JsonNamingPolicy.CamelCase });
        using var doc = JsonDocument.Parse(json);
        var orders = doc.RootElement.EnumerateArray().First(t => t.GetProperty("dbName").GetString() == "Orders");
        var targets = orders.GetProperty("singleJoins").EnumerateArray()
            .Select(j => j.GetProperty("destinationTable").GetString()).ToList();

        targets.Should().Contain("Customers", "control: an ordinary foreign key is listed");
        targets.Should().NotContain("OrderStatus");
    }

    /// <summary>Minimal context: the resolver only reads the graphQlName argument.</summary>
    private sealed class NullArgContext : IBifrostFieldContext
    {
        public string FieldName => "_dbSchema";
        public string? FieldAlias => null;
        public object? Source => null;
        public IReadOnlyList<object> Path => Array.Empty<object>();
        public IDictionary<string, object?> UserContext => new Dictionary<string, object?>();
        public IServiceProvider? RequestServices => null;
        public bool HasSubFields => true;
        public object Document => null!;
        public object Operation => null!;
        public object Variables => null!;
        public IDictionary<string, object?> InputExtensions => new Dictionary<string, object?>();
        public CancellationToken CancellationToken => CancellationToken.None;
        public bool HasArgument(string name) => false;
        public T? GetArgument<T>(string name) => default;
    }
}
