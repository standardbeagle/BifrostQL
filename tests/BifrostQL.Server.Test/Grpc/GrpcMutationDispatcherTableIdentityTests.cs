using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Server.Grpc;
using FluentAssertions;
using NSubstitute;
using Xunit;

namespace BifrostQL.Server.Test.Grpc
{
    /// <summary>
    /// Each gRPC write method is bound to one <see cref="IDbTable"/>, and the intent it builds must name
    /// a table the mutation executor resolves back to that same table. The dispatcher passed the bare
    /// <see cref="IDbTable.DbName"/>; with <c>sales.orders</c> and <c>hr.orders</c> both write-enabled,
    /// the executor's client-name rule finds <c>orders</c> ambiguous, so both tables' advertised
    /// Insert/Update/Delete methods failed. The model is a real <see cref="DbModel"/>.
    /// </summary>
    public sealed class GrpcMutationDispatcherTableIdentityTests
    {
        private static DbTable Table(string schema, string name)
        {
            var columns = new[]
            {
                new ColumnDto { ColumnName = "id", GraphQlName = "id", DataType = "int", OrdinalPosition = 1, IsPrimaryKey = true },
                new ColumnDto { ColumnName = "name", GraphQlName = "name", DataType = "nvarchar", OrdinalPosition = 2 },
            };
            return new DbTable
            {
                DbName = name,
                GraphQlName = $"{schema}_{name}",
                NormalizedName = name,
                TableSchema = schema,
                TableType = "BASE TABLE",
                ColumnLookup = columns.ToDictionary(c => c.DbName, StringComparer.OrdinalIgnoreCase),
                GraphQlLookup = columns.ToDictionary(c => c.GraphQlName, StringComparer.OrdinalIgnoreCase),
                Metadata = new Dictionary<string, object?>(),
            };
        }

        [Theory]
        [InlineData("insert", "sales")]
        [InlineData("update", "hr")]
        [InlineData("delete", "hr")]
        [InlineData("delete", "sales")]
        public async Task The_intent_names_a_table_that_resolves_to_the_methods_own_table(string verb, string schema)
        {
            var sales = Table("sales", "orders");
            var hr = Table("hr", "orders");
            IDbModel model = new DbModel { Tables = [sales, hr], Metadata = new Dictionary<string, object?>() };
            var target = schema == "sales" ? sales : hr;

            MutationIntent? captured = null;
            var executor = Substitute.For<IMutationIntentExecutor>();
            executor.ExecuteAsync(Arg.Do<MutationIntent>(i => captured = i), Arg.Any<CancellationToken>())
                .Returns(Task.FromResult(new MutationIntentResult { AffectedRows = 1 }));
            var values = new Dictionary<string, object?> { ["id"] = 0, ["name"] = "n" };
            var user = new Dictionary<string, object?>();

            _ = verb switch
            {
                "insert" => await GrpcMutationDispatcher.InsertAsync(executor, target, values, user, null, null, CancellationToken.None),
                "update" => await GrpcMutationDispatcher.UpdateAsync(executor, target, values, user, null, null, CancellationToken.None),
                _ => await GrpcMutationDispatcher.DeleteAsync(executor, target, values, user, null, null, CancellationToken.None),
            };

            captured.Should().NotBeNull();
            model.TryGetTableFromClientName(captured!.Table, out var resolved).Should().BeTrue(
                "the executor must be able to resolve the name the dispatcher hands it");
            resolved.Should().BeSameAs(target);
        }
    }
}
