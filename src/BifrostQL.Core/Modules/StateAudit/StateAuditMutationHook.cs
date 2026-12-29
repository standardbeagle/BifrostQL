using System.Data.Common;
using System.Globalization;
using System.Text.Json;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Utils;

namespace BifrostQL.Core.Modules.StateAudit;

/// <summary>
/// Writes the audit row of every state transition on a <c>state-audit: in-transaction</c> table,
/// after the UPDATE changed the row and on its connection and transaction: the transition and its
/// audit row commit together, and an audit row that cannot be written rolls the transition back.
/// An update that changes no row, or makes no transition, writes none.
/// <para>The INSERT is the engine's own statement, as change history's is. It does not go through
/// the audit table's mutation pipeline, so no policy on that table can refuse it and none of its
/// stamps run: the configured columns are the whole row.</para>
/// </summary>
public sealed class StateAuditMutationHook : IInTransactionSetMutationHook
{
    /// <summary>The one answer when a transition cannot be recorded; the audit table's own error stays on the server.</summary>
    internal const string NotRecordedMessage = "This change could not be recorded in its audit log, so it was not made.";

    public bool AppliesTo(IDbTable table) => StateAuditConfig.For(table).InTransaction;

    public async ValueTask AfterSetWriteInTransactionAsync(MutationSetContext context)
    {
        var audit = StateAuditConfig.For(context.Table);
        if (!audit.InTransaction)
            return;

        foreach (var row in context.Rows)
        {
            if (!row.MutationState.TryGetValue(StateTransitionInfo.MutationStateKey, out var parked)
                || parked is not StateTransitionInfo transition)
                continue;

            var model = context.Model ?? transition.Model;
            var dialect = context.Dialect
                ?? throw new InvalidOperationException("The state-transition audit ran without the write's dialect.");
            // Model load checked the table. Its absence now means the model changed underneath, and
            // a transition that cannot be recorded must not commit.
            var target = audit.FindTarget(model)
                ?? throw new InvalidOperationException($"The state-transition audit table '{audit.TargetName}' is not in the model.");

            var values = Values(audit, target, transition, context.UserContext);
            var tableRef = dialect.TableReference(target.TableSchema, target.DbName);
            int written;
            try
            {
                written = await MutationCommandExecutor.ExecuteCountedWrite(
                    context.Connection, context.Transaction, dialect,
                    MutationCommandExecutor.BuildInsertInto(dialect, target, tableRef, values.Keys) + ";",
                    values, cancellationToken: context.CancellationToken);
            }
            catch (DbException ex) when (!IsTransient(ex))
            {
                // The caller wrote another table: this one's constraint names and columns are not
                // theirs to read. The driver's error stays the inner exception, for the log and for
                // what the model chose to pass on (db-refusal, db-error-passthrough).
                throw new BifrostExecutionError(NotRecordedMessage, ex) { ErrorCode = BifrostExecutionError.DatabaseErrorCode };
            }
            // A trigger can drop the row without an error (a BEFORE INSERT returning NULL, RAISE(IGNORE)).
            if (written == 0)
                throw new BifrostExecutionError(NotRecordedMessage) { ErrorCode = BifrostExecutionError.DatabaseErrorCode };
        }
    }

    // A deadlock or a timeout is about the moment, not the audit row, and says to try again.
    private static bool IsTransient(DbException ex)
        => BifrostExecutionError.FromDatabaseException(ex).ErrorCode
            is BifrostExecutionError.SaveConflictCode or BifrostExecutionError.StatementTimeoutCode;

    // The time is UTC. A column that keeps no zone gets a time that names none: PostgreSQL turns a
    // time marked UTC into the session's zone on its way into a plain timestamp.
    private static DateTime Now(ColumnDto column)
        => StringNormalizer.NormalizeType(column.DataType) is "timestamptz" or "timestamp with time zone" or "datetimeoffset"
            ? DateTime.UtcNow
            : DateTime.SpecifyKind(DateTime.UtcNow, DateTimeKind.Unspecified);

    // Everything but the time is written as text: the INSERT casts it to its column's type, so an
    // actor or a tenant lands in a numeric, uuid or text column alike.
    private static Dictionary<string, object?> Values(
        StateAuditConfig audit, IDbTable target, StateTransitionInfo transition, IDictionary<string, object?> userContext)
    {
        var values = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
        foreach (var (field, name) in audit.Columns)
        {
            var column = target.ColumnLookup[name];
            object? value = field switch
            {
                MetadataKeys.StateMachine.AuditField.Action => transition.AuditAction,
                MetadataKeys.StateMachine.AuditField.Entity => transition.Entity,
                MetadataKeys.StateMachine.AuditField.EntityId => JsonSerializer.Serialize(transition.EntityKey),
                MetadataKeys.StateMachine.AuditField.Actor => transition.Actor,
                MetadataKeys.StateMachine.AuditField.Tenant => Convert.ToString(
                    TenantFilterTransformer.ReadTenantValue(transition.Model, userContext), CultureInfo.InvariantCulture) is { Length: > 0 } tenant
                    ? tenant : null,
                MetadataKeys.StateMachine.AuditField.From => transition.From,
                MetadataKeys.StateMachine.AuditField.To => transition.To,
                MetadataKeys.StateMachine.AuditField.Event => transition.EventName,
                MetadataKeys.StateMachine.AuditField.Reason => transition.Reason,
                MetadataKeys.StateMachine.AuditField.At => Now(column),
                _ => throw new InvalidOperationException($"Unknown audit field '{field}'."),
            };
            // Nothing to record (no tenant, no reason) leaves the column to its default.
            if (value is null && column.HasDefault)
                continue;
            // The database's own spelling: the identifier is quoted, and PostgreSQL compares its case.
            values[column.ColumnName] = value;
        }
        return values;
    }
}
