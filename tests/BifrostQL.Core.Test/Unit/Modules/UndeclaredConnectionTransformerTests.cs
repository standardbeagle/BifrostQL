using System.Data.Common;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.QueryModel;
using BifrostQL.Core.QueryModel.TestFixtures;
using BifrostQL.Sqlite;
using FluentAssertions;
using Microsoft.Data.Sqlite;
using Xunit;

namespace BifrostQL.Core.Test.Modules;

/// <summary>
/// In a phase that judges a batch's rows before it writes them, the wrap notices a host's transformer
/// that reads through the write's connection or transaction without declaring it
/// (<see cref="MutationTransformContext.StoredRowRead"/>).
/// </summary>
public sealed class UndeclaredConnectionTransformerTests
{
    private static readonly IDbModel Model = DbModelTestFixture.Create()
        .WithTable("orders", t => t.WithPrimaryKey("id").WithColumn("title", "nvarchar"))
        .Build();

    public static TheoryData<string> Reads => new() { "connection", "transaction", "row", "applies", "no dialect" };

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task An_undeclared_read_is_noted(string read)
        => (await RunAsync(new Rule(read, declared: false))).StoredRowRead.Should().BeTrue();

    [Theory]
    [MemberData(nameof(Reads))]
    public async Task A_declared_read_is_not(string read)
        => (await RunAsync(new Rule(read, declared: true))).StoredRowRead.Should().BeFalse();

    [Fact]
    public async Task A_read_outside_a_hosts_transformer_is_not_noted()
    {
        var context = await RunAsync(new Rule("nothing", declared: false));
        _ = context.With().Connection;
        _ = context.Transaction;

        context.StoredRowRead.Should().BeFalse();
    }

    /// <summary>A rule may render SQL text with the dialect and read nothing.</summary>
    [Fact]
    public async Task A_dialect_that_is_there_is_not_a_read()
        => (await RunAsync(new Rule("no dialect", declared: false), SqliteDialect.Instance)).StoredRowRead.Should().BeFalse();

    /// <summary>The watch ends with a transformer that throws, too.</summary>
    [Fact]
    public async Task A_read_after_a_transformer_threw_is_not_noted()
    {
        var context = Context();
        var act = async () => await ChainOf(new Rule("throws", declared: false))
            .TransformAsync(Model.GetTableFromDbName("orders"), MutationType.Insert, new() { ["title"] = "a" }, context);

        await act.Should().ThrowAsync<InvalidOperationException>();
        _ = context.Connection;
        context.StoredRowRead.Should().BeFalse();
    }

    private static async Task<MutationTransformContext> RunAsync(IMutationTransformer rule, ISqlDialect? dialect = null)
    {
        var context = Context(dialect);
        await ChainOf(rule).TransformAsync(
            Model.GetTableFromDbName("orders"), MutationType.Insert, new() { ["title"] = "a" }, context);
        return context;
    }

    private static MutationTransformersWrap ChainOf(IMutationTransformer rule) => new() { Transformers = new[] { rule } };

    private static MutationTransformContext Context(ISqlDialect? dialect = null) => new MutationTransformContext
    {
        Model = Model,
        UserContext = new Dictionary<string, object?>(),
        Connection = new SqliteConnection(),
        Dialect = dialect,
    }.WithStoredRowTracking();

    private sealed class Rule(string read, bool declared) : IMutationTransformer
    {
        public int Priority => 250;

        public bool RequiresWriteTransaction(IDbTable table) => declared;

        public bool AppliesTo(IDbTable table, MutationType mutationType, MutationTransformContext context)
            => read != "applies" || context.Connection is not null;

        public async ValueTask<MutationTransformResult> TransformAsync(
            IDbTable table, MutationType mutationType, Dictionary<string, object?> data, MutationTransformContext context)
        {
            DbConnection? connection = null;
            DbTransaction? transaction = null;
            switch (read)
            {
                case "connection": connection = context.Connection; break;
                case "transaction": transaction = context.Transaction; break;
                case "no dialect": _ = context.Dialect; break;
                case "throws": throw new InvalidOperationException();
                case "row":
                    // The context has no dialect, so the helper refuses after it looked.
                    var load = () => context.LoadRowForUpdateAsync(table, new[] { "id" }, data);
                    await load.Should().ThrowAsync<BifrostQL.Core.Resolvers.BifrostExecutionError>();
                    break;
            }
            _ = (connection, transaction);
            return new MutationTransformResult { MutationType = mutationType, Data = data };
        }
    }
}
