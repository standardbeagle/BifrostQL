namespace BifrostQL.Core.Resolvers
{
    /// <summary>
    /// A write refused because of a value the caller sent: a model validation rule, or a column the
    /// value does not fit. It carries the code and message any other refusal would; the type is what
    /// lets a front door with no channel for the message still tell the caller the value was at
    /// fault rather than the server.
    /// </summary>
    internal sealed class ValueRefusedError : BifrostExecutionError
    {
        public ValueRefusedError(string message)
            : base(message)
        {
        }
    }
}
