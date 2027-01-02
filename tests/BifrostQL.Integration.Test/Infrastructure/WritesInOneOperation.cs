using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Operations;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;

namespace BifrostQL.Integration.Test.Infrastructure;

/// <summary>
/// A server operation that writes the given rows one after another in its transaction, which is one
/// change set. A batch can't stand in for it: it merges its actions on one row before it writes.
/// The model exposes it with <see cref="Metadata"/>.
/// </summary>
public sealed class WritesInOneOperation(string table, IReadOnlyList<MutationBatchAction> writes) : IBifrostOperation
{
    public const string Metadata = "operations: writeRows; operations-tenant: optional";

    public string Name => "writeRows";
    public BifrostOperationKind Kind => BifrostOperationKind.Mutation;
    public string Signature => ": Int";

    public async ValueTask<object?> ExecuteAsync(BifrostOperationContext context)
    {
        foreach (var write in writes)
        {
            var changed = write.Action switch
            {
                MutationIntentAction.Insert => await context.InsertAsync(table, write.Data) is null ? 0 : 1,
                MutationIntentAction.Update => await context.UpdateAsync(table, write.Data),
                MutationIntentAction.Delete => await context.DeleteAsync(table, write.Data),
                _ => throw new NotSupportedException($"{write.Action}"),
            };
            if (changed != 1)
                throw new InvalidOperationException($"{write.Action} of {table} changed {changed} rows");
        }
        return writes.Count;
    }

    /// <summary>Runs the operation over <paramref name="hooks"/>, and throws what refused it.</summary>
    public async Task RunAsync(
        IDbModel model, IDbConnFactory database, IMutationTransformers transformers, IServiceProvider hooks, IDictionary<string, object?> user)
    {
        var schema = DbSchema.FromModel(model, null, [this]);
        var result = await new DocumentExecuter().ExecuteAsync(options =>
        {
            options.Schema = schema;
            options.Query = $"mutation {{ {Name} }}";
            options.RequestServices = new WithTransformers(transformers, hooks);
            options.UserContext = new Dictionary<string, object?>(user);
            options.Extensions = new Inputs(new Dictionary<string, object?>
            {
                ["model"] = model, ["connFactory"] = database,
                ["tableReaderFactory"] = new SqlExecutionManager(model, schema, NullQueryTransformerService.Instance),
            });
        });
        if (result.Errors is { Count: > 0 } errors)
            throw new InvalidOperationException($"the operation was refused: {errors[0].Message}", errors[0]);
    }

    private sealed class WithTransformers(IMutationTransformers transformers, IServiceProvider rest) : IServiceProvider
    {
        public object? GetService(Type type) => type == typeof(IMutationTransformers) ? transformers : rest.GetService(type);
    }
}
