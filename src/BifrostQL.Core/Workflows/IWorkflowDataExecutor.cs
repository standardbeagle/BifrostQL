namespace BifrostQL.Core.Workflows;

/// <summary>
/// Data operations available to workflow steps. Server implementations must
/// route these calls through the normal BifrostQL GraphQL pipeline, and pass
/// <c>cancellationToken</c> to it so a caller that goes away stops the work.
/// </summary>
public interface IWorkflowDataExecutor
{
    Task<IDictionary<string, object?>?> QuerySingleAsync(
        string table, object id, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default);

    Task InsertAsync(
        string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default);

    /// <summary>
    /// Updates one row by its key columns and returns the number of rows affected: 0 when no row has
    /// the key, or none the caller may write.
    /// </summary>
    Task<int> UpdateAsync(
        string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default);

    /// <summary>
    /// Moves one row from <see cref="WorkflowTransition.From"/> to <see cref="WorkflowTransition.To"/>.
    /// The write carries only the key and the state column, and lands only while the row still
    /// holds <see cref="WorkflowTransition.From"/>: a row another writer moved after the step read
    /// it affects no rows and fails with the CONFLICT error code.
    /// </summary>
    Task TransitionAsync(
        WorkflowTransition transition, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default);
}

/// <summary>
/// A <see cref="IWorkflowDataExecutor"/> that can run several calls as one transaction.
/// <see cref="WorkflowRunner"/> runs a workflow's steps in one when its executor is one of these.
/// </summary>
public interface ITransactionalWorkflowExecutor : IWorkflowDataExecutor
{
    /// <summary>
    /// Runs <paramref name="work"/> with every read and write it makes through its
    /// <see cref="IWorkflowTransaction"/> on one connection and transaction. It commits when
    /// <paramref name="work"/> returns and rolls back when it throws, and that exception is
    /// rethrown unchanged. A failed or refused write rolls the transaction back even when
    /// <paramref name="work"/> catches its exception; the call then throws
    /// <see cref="InvalidOperationException"/> carrying the write's error.
    /// </summary>
    Task<T> RunInTransactionAsync<T>(
        Func<IWorkflowTransaction, Task<T>> work, CancellationToken cancellationToken = default);
}

/// <summary>
/// The reads and writes of one workflow transaction
/// (<see cref="ITransactionalWorkflowExecutor.RunInTransactionAsync{T}"/>). Each call runs the
/// pipeline it runs outside one, as the user context it is given, and a read sees the
/// transaction's uncommitted writes. Post-commit observers run once the transaction commits.
/// Calls run one at a time, and none is accepted after the transaction has ended.
/// </summary>
public interface IWorkflowTransaction : IWorkflowDataExecutor
{
    /// <summary>
    /// Inserts one row and returns its key, as the generated <c>insert</c> field does: the
    /// single-column key written or generated.
    /// </summary>
    new Task<object?> InsertAsync(
        string table, object values, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default);

    /// <summary>
    /// Deletes the row <paramref name="key"/> names by its key columns (a soft delete where the
    /// table declares one) and returns the number of rows affected.
    /// </summary>
    Task<int> DeleteAsync(
        string table, object key, IDictionary<string, object?> userContext, CancellationToken cancellationToken = default);
}

/// <summary>One state transition: the row <see cref="Id"/> of <see cref="Table"/>, by its single-column key.</summary>
public sealed record WorkflowTransition(string Table, object Id, string StateColumn, string From, string To);
