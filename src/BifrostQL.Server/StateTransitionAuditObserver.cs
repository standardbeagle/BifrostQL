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

        var audit = new Dictionary<string, object?>
        {
            ["action"] = transition.AuditAction,
            ["entity_type"] = transition.Entity,
            // The full key as JSON, the same shape the history trail records as entity_id,
            // so a composite-key row is named by every key column.
            ["entity_id"] = System.Text.Json.JsonSerializer.Serialize(transition.EntityKey),
            ["actor_user_id"] = ToAuditNumericValue(transition.Actor),
            ["summary"] = transition.EventName ?? "StateTransitioned",
            ["created_at"] = DateTime.UtcNow.ToString("yyyy-MM-dd HH:mm:ss", CultureInfo.InvariantCulture),
        };

        // The tenant the tenant filter scopes by: the model's tenant-context-key, not the
        // mapper's default key, read by the one tenant reader (a raw principal claim's
        // one-element array is its single value).
        var tenantId = TenantFilterTransformer.ReadTenantValue(transition.Model, userContext);
        if (tenantId is not null)
            audit["tenant_id"] = ToAuditNumericValue(tenantId);

        using var write = Core.Workflows.WriteEndpoint.Enter(transition.Model);
        await _executor.InsertAsync("audit_log", audit, BuildAuditContext(userContext));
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

    private static object? ToAuditNumericValue(object? value)
    {
        if (value is null)
            return null;

        if (value is byte or sbyte or short or ushort or int or uint or long or ulong)
            return value;

        var text = value.ToString();
        if (string.IsNullOrWhiteSpace(text))
            return null;

        return long.TryParse(text, NumberStyles.Integer, CultureInfo.InvariantCulture, out var numericValue)
            ? numericValue
            : value;
    }
}
