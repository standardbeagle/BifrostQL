using System.Text.Json;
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
        var values = ProposedValues(context.HasArgument("values") ? context.GetArgument<object?>("values") : null);

        // The write path's client-name rule: an unknown, ambiguous or hidden table is one sanitized
        // miss, and a history target takes no client writes.
        if (!_model.TryGetTableFromClientName(tableName, out var table)
            || Schema.HistorySurface.ResolveTargets(_model).Contains(table))
            throw BifrostErrorSink.LookupMiss(
                "The requested table was not found.",
                $"_canCreate table miss: '{tableName}'.",
                nameof(CanCreateResolver));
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

    /// <summary>
    /// The proposed row: the <c>JSON</c> scalar hands the argument over as JSON text (a variable's
    /// object, or a string literal), which must be an object. Each member becomes the CLR value a
    /// GraphQL input of that shape would bind: text, a whole number as <see cref="long"/>, any other
    /// number as <see cref="decimal"/>, a boolean, or null; a nested object or array stays JSON text.
    /// </summary>
    private static Dictionary<string, object?> ProposedValues(object? argument)
    {
        var values = new Dictionary<string, object?>(StringComparer.Ordinal);
        switch (argument)
        {
            case null:
                return values;
            case IDictionary<string, object?> map:
                foreach (var (key, value) in map)
                    values[key] = value;
                return values;
            case string text:
            {
                JsonDocument document;
                try
                {
                    document = JsonDocument.Parse(text);
                }
                catch (JsonException)
                {
                    throw new BifrostExecutionError("values must be a JSON object of column values.");
                }
                using (document)
                {
                    if (document.RootElement.ValueKind != JsonValueKind.Object)
                        throw new BifrostExecutionError("values must be a JSON object of column values.");
                    foreach (var member in document.RootElement.EnumerateObject())
                        values[member.Name] = member.Value.ValueKind switch
                        {
                            JsonValueKind.String => member.Value.GetString(),
                            JsonValueKind.Number => member.Value.TryGetInt64(out var whole) ? whole : member.Value.GetDecimal(),
                            JsonValueKind.True => true,
                            JsonValueKind.False => false,
                            JsonValueKind.Null => null,
                            _ => member.Value.GetRawText(),
                        };
                }
                return values;
            }
            default:
                throw new BifrostExecutionError("values must be a JSON object of column values.");
        }
    }

    ValueTask<object?> IFieldResolver.ResolveAsync(IResolveFieldContext context)
        => ResolveAsync(new BifrostFieldContextAdapter(context));
}
