using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using System.Globalization;

namespace BifrostQL.Server;

/// <summary>
/// Writes a transition's <c>audit_log</c> row after the transition committed. A table with
/// <c>state-audit: in-transaction</c> already has its row, written with the transition
/// (<see cref="Core.Modules.StateAudit.StateAuditMutationHook"/>), so this writes none for it.
/// </summary>
public sealed class StateTransitionAuditObserver : IStateTransitionObserver
{
    private const string AuditTable = MetadataKeys.StateMachine.DefaultAuditTable;

    private readonly IBifrostWorkflowExecutor _executor;

    public StateTransitionAuditObserver(IBifrostWorkflowExecutor executor)
    {
        _executor = executor;
    }

    public async ValueTask OnTransitionAsync(
        StateTransitionInfo transition,
        IDictionary<string, object?> userContext)
    {
        if (transition is null) throw new ArgumentNullException(nameof(transition));
        if (userContext is null) throw new ArgumentNullException(nameof(userContext));

        if (Core.Modules.StateAudit.StateAuditConfig.For(transition.Table).InTransaction)
            return;

        var target = ModelTableReference.Find(transition.Model, AuditTable)
            ?? ModelTableReference.Find(transition.Model.HiddenTables, AuditTable);
        var audit = new Dictionary<string, object?>
        {
            ["action"] = transition.AuditAction,
            ["entity_type"] = transition.Entity,
            // The full key as JSON, the same shape the history trail records as entity_id,
            // so a composite-key row is named by every key column.
            ["entity_id"] = System.Text.Json.JsonSerializer.Serialize(transition.EntityKey),
            ["actor_user_id"] = ToColumnValue(transition.Model, target, "actor_user_id", "user id", transition.Actor),
            ["summary"] = transition.EventName ?? "StateTransitioned",
            ["created_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };

        // The tenant the tenant filter scopes by: the model's tenant-context-key, not the
        // mapper's default key, read by the one tenant reader (a raw principal claim's
        // one-element array is its single value).
        var tenantId = TenantFilterTransformer.ReadTenantValue(transition.Model, userContext);
        if (tenantId is not null)
            audit["tenant_id"] = ToColumnValue(transition.Model, target, "tenant_id", "tenant", tenantId);

        using var write = Core.Workflows.WriteEndpoint.Enter(transition.Model);
        await _executor.InsertAsync(AuditTable, audit, BuildAuditContext(userContext));
    }

    private static IDictionary<string, object?> BuildAuditContext(IDictionary<string, object?> userContext)
    {
        // The audit row is the engine's bookkeeping for a transition the caller was already
        // allowed to make, so it passes the audit table's policy grants as the engine, never
        // through a role a caller could also hold.
        var auditContext = UserContexts.Copy(userContext);
        auditContext[PolicyIdentity.EngineContextKey] = PolicyIdentity.EngineMarker;
        return auditContext;
    }

    /// <summary>
    /// <paramref name="text"/> as a value of the type <paramref name="columnName"/> has in
    /// <paramref name="target"/>: text stays as it is, leading zeros too. A value the column cannot hold throws,
    /// naming the table and the column and not the value, which is caller data. Without the table or the
    /// column in the model the text goes on unchanged, and the insert reports what is missing.
    /// </summary>
    private static object? ToColumnValue(IDbModel model, IDbTable? target, string columnName, string what, string? text)
    {
        if (string.IsNullOrWhiteSpace(text))
            return null;
        var column = target?.Columns.FirstOrDefault(c => string.Equals(c.DbName, columnName, StringComparison.OrdinalIgnoreCase));
        if (column is null)
            return text;

        // By the range the engine stores, not the width the type name has in .NET: a SQLite INTEGER holds 64 bits.
        if (model.TypeMapper.GetIntegerRange(column.EffectiveDataType) is { } range
            && decimal.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var number)
            && number >= range.Min && number <= range.Max)
            return number <= long.MaxValue ? (long)number : (ulong)number;

        if (!ContextValueCoercer.TryConvert(model.TypeMapper, text, column, out var value))
            throw new InvalidOperationException(
                $"The audit row was not written: the {what} does not fit the column '{column.DbName}' " +
                $"({column.EffectiveDataType}) of '{target!.TableSchema}.{target.DbName}'.");

        // SQLite keeps a uuid as text, and its driver writes a Guid in upper case, so the usual form stays as given.
        return value is Guid && Guid.TryParseExact(text, "D", out _) ? text : value;
    }
}
