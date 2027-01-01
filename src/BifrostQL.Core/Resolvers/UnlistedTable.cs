using System.Diagnostics.CodeAnalysis;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules.Approval;
using BifrostQL.Core.Storage;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// How a GraphQL field that names a table in an argument answers for a table <c>_dbSchema</c> does
/// not list to the caller (<see cref="SchemaReadVisibility.IsListed"/>): as for a table that does not
/// exist, whatever the refusal was. What succeeds is not touched, so a caller who may write a table
/// but not read it still writes it. A listed table keeps its own refusals.
/// </summary>
internal static class UnlistedTable
{
    public const string NotFoundMessage = "The requested table was not found.";

    /// <summary>
    /// The table a client names: by <see cref="IDbModel.TryGetTableFromClientName"/>, and a bare name
    /// several schemas have is the one of them the caller is shown, if that is exactly one.
    /// </summary>
    public static bool TryResolve(
        IDbModel model, string clientName, IDictionary<string, object?> userContext, [NotNullWhen(true)] out IDbTable? table)
    {
        if (!model.TryGetTableFromClientName(clientName, out table))
            table = SchemaReadVisibility.FindByClientName(
                SchemaReadVisibility.Project(model, userContext).Where(t => t.Columns.Count > 0).ToList(), clientName)?.Table;
        return table is not null;
    }

    /// <summary>Whether <paramref name="ex"/> refuses the caller something about a table they are not shown.</summary>
    public static bool Hides(Exception ex, IDbTable table, IDictionary<string, object?> userContext)
        => IsRefusal(ex) && !SchemaReadVisibility.IsListed(table, userContext);

    /// <summary>The answer a missing table gives. The refusal it stands for goes to the server's log.</summary>
    public static BifrostExecutionError NotFound(IDbTable table, string refusal, string site)
        => BifrostErrorSink.LookupMiss(
            NotFoundMessage, $"{table.TableSchema}.{table.DbName} is not listed to the caller: {refusal}", site);

    // The rest is what became of a write the caller was let make, or a fault of the server: a caller
    // who may not use the table never gets that far, and one who may has to learn it.
    private static bool IsRefusal(Exception ex) => ex switch
    {
        FileObjectResidueException => false,
        BifrostExecutionError error => error.ErrorCode is not (
            ApprovalInterceptMutationHook.PendingApprovalCode
            or FileStorageErrors.StorageFailedCode
            or BifrostExecutionError.ConflictCode
            or BifrostExecutionError.SaveConflictCode
            or BifrostExecutionError.StatementTimeoutCode
            or BifrostExecutionError.DatabaseErrorCode
            or BifrostExecutionError.ConnectionFailedCode
            or QueryIntentExecutor.StaleModelCode),
        // A recordId that is not a value of the key column's type.
        _ => ContextValueCoercer.IsCoercionFailure(ex),
    };
}
