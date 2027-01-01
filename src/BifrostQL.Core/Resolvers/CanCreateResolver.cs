using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using GraphQL;
using GraphQL.Resolvers;
using Microsoft.Extensions.DependencyInjection;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// Resolves <c>_canCreate(table, values)</c>: whether the caller's insert of a row holding
/// <c>values</c> into <c>table</c> would pass policy, asked before the row exists, so a client
/// offers a create only to a caller the server would let make it. It writes nothing.
///
/// <para>The answer runs the code the insert path runs, on the same values: the security band of
/// the request's own mutation chain (<see cref="PolicyMutationTransformer"/>: the table's
/// <c>create</c> action and the column write rules for the columns named;
/// <see cref="TenantMutationTransformer"/>: the tenant pin; <see cref="AutoFilterMutationTransformer"/>:
/// the auto-filter claims), through <see cref="MutationTransformersWrap.TransformAsync"/>, then the
/// write scope with its admin and exempt bypass (<see cref="WriteScope.Binds"/>) over the row the
/// chain settled on, rendered by <see cref="WriteScope.Render"/> (the
/// <see cref="WriteScopeGuard.InsertedRowCheck"/> the insert would run). The database login's own
/// grants narrow it as they narrow <c>_dbSchema.allowedActions</c>. A column the values leave out
/// matches no write-scope term. Validation, constraints, triggers, defaults and the other rules a
/// write runs (self deny, state machine, tenant foreign keys) are not judged: they still refuse,
/// or fill, at the write.</para>
///
/// <para>For a table <c>_dbSchema</c> does not list to the caller the answer is true or, instead of
/// false, that of a table that does not exist (<see cref="UnlistedTable"/>).</para>
/// </summary>
public sealed class CanCreateResolver : IBifrostResolver, IFieldResolver
{
    public const string FieldName = "_canCreate";

    private readonly IDbModel _model;

    public CanCreateResolver(IDbModel model)
    {
        _model = model;
    }

    public async ValueTask<object?> ResolveAsync(IBifrostFieldContext context)
    {
        var tableName = context.GetArgument<string>("table") ?? "";
        var values = JsonObjectArgument.Read(context, "values", "column values") ?? new Dictionary<string, object?>();

        // The write path's client-name rule: an unknown, ambiguous or hidden table is one sanitized
        // miss, and a history target takes no client writes.
        if (!UnlistedTable.TryResolve(_model, tableName, context.UserContext, out var table)
            || Schema.HistorySurface.ResolveTargets(_model).Contains(table))
            throw BifrostErrorSink.LookupMiss(
                UnlistedTable.NotFoundMessage,
                $"_canCreate table miss: '{tableName}'.",
                nameof(CanCreateResolver));

        try
        {
            return await WouldInsertAsync(context, table, values)
                || (SchemaReadVisibility.IsListed(table, context.UserContext)
                    ? false
                    : throw UnlistedTable.NotFound(table, "the insert would be refused", nameof(CanCreateResolver)));
        }
        catch (Exception ex) when (UnlistedTable.Hides(ex, table, context.UserContext))
        {
            throw UnlistedTable.NotFound(table, ex.Message, nameof(CanCreateResolver));
        }
    }

    private async Task<bool> WouldInsertAsync(
        IBifrostFieldContext context, IDbTable table, Dictionary<string, object?> values)
    {
        foreach (var field in values.Keys)
        {
            if (!table.GraphQlLookup.ContainsKey(field) && !table.ColumnLookup.ContainsKey(field))
                throw BifrostErrorSink.LookupMiss(
                    "A field in values is not a column of the requested table.",
                    $"_canCreate column miss on {table.TableSchema}.{table.DbName}: '{field}'.",
                    nameof(CanCreateResolver));
        }

        if (!table.LoginGrants.Allows(PolicyAction.Create))
            return false;

        var registered = context.RequestServices?.GetService<IMutationTransformers>()
            ?? throw new BifrostExecutionError(
                "_canCreate requires the mutation transformer pipeline, which is not registered for this request.");
        var chain = new MutationTransformersWrap
        {
            Transformers = BifrostProfileRegistry.FilterBy(registered, context.UserContext)
                .Where(t => t is PolicyMutationTransformer or TenantMutationTransformer or AutoFilterMutationTransformer)
                .ToArray(),
        };

        var bifrost = new BifrostContextAdapter(context);
        // The write scope reads its membership tables; only a caller it binds needs a connection.
        await using var connection = WriteScope.Binds(table, context.UserContext) ? bifrost.ConnFactory.GetConnection() : null;
        if (connection is not null)
            await connection.OpenAsync(context.CancellationToken);

        var transformContext = new MutationTransformContext
        {
            Model = _model,
            UserContext = context.UserContext,
            Services = context.RequestServices,
            Connection = connection,
            Dialect = connection is null ? null : bifrost.ConnFactory.Dialect,
            CancellationToken = context.CancellationToken,
            // The question is policy, not whether this request carries an operation id: a table
            // that requires one is answered as for a write that carries it.
            RecordsOperationId = true,
        };

        try
        {
            var result = await chain.TransformAsync(table, MutationType.Insert, values, transformContext);
            if (result.Errors.Length > 0)
                return false;
            if (result.InsertedRowCheck is { } check)
                return await check.ProposedRowInScopeAsync(result.Data);
            return true;
        }
        catch (BifrostExecutionError ex) when (ex.ErrorCode == BifrostExecutionError.AccessDeniedCode)
        {
            // A context key a tenant pin, an auto-filter claim or the write scope needs is missing:
            // the insert fails closed the same way, so the answer is no.
            return false;
        }
    }

    ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
        => ResolveAsync(new BifrostFieldContextAdapter(context));
}
