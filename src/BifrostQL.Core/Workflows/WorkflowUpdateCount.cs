namespace BifrostQL.Core.Workflows;

/// <summary>
/// Carries an update's affected-row count from the generated <c>update</c> field back to the workflow
/// executor that ran it. The field's own value cannot tell: it is the row's key on a table with a
/// single-column key, and 0 both for no row and for a row whose key is 0.
///
/// <para>Travels in the write's user context, like <see cref="WorkflowTransitionGuard"/>, and only this
/// type under the key is read, so nothing a caller puts there counts. The last report stands: a write
/// that an observer issues under the same context reports before the update it observed does.</para>
/// </summary>
internal sealed class WorkflowUpdateCount
{
    internal const string ContextKey = "_bifrost_workflow_update_count";

    /// <summary>The rows the update affected, or null when no update ran (a replayed operation id).</summary>
    internal int? Rows { get; private set; }

    internal static void Report(IDictionary<string, object?> userContext, int affectedRows)
    {
        if (userContext.TryGetValue(ContextKey, out var value) && value is WorkflowUpdateCount count)
            count.Rows = affectedRows;
    }
}
