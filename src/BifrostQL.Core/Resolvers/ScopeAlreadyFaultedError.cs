namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// What <see cref="OperationWriteScope.ThrowIfFaulted"/> answers: the statement never ran, because an
    /// earlier one in the scope failed. A type of its own, so a workflow's trace can tell the step that
    /// failed from the ones turned away after it.
    /// </summary>
    internal sealed class ScopeAlreadyFaultedError(string message, Exception firstFault) : BifrostExecutionError(message, firstFault);
}
