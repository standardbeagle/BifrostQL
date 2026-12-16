namespace BifrostQL.Server
{
    /// <summary>
    /// Options for the GraphQL HTTP mount (<see cref="BifrostHttpMiddleware"/>). Configure with
    /// <c>services.Configure&lt;BifrostHttpOptions&gt;(o =&gt; ...)</c>; an unconfigured host gets
    /// the defaults below.
    /// </summary>
    public sealed class BifrostHttpOptions
    {
        /// <summary>
        /// How a statement the database cancelled at its own time limit (PostgreSQL
        /// <c>statement_timeout</c>, SQLSTATE <c>57014</c>, or a driver command timeout) is answered.
        /// By default (<c>false</c>) the mount answers it itself, like every other database
        /// condition: HTTP 200 with a GraphQL error whose <c>extensions.code</c> is
        /// <c>STATEMENT_TIMEOUT</c>, with a sentence a client can show
        /// (<see cref="BifrostQL.Core.Resolvers.BifrostExecutionError.StatementTimeoutMessage"/>).
        /// <para>Set it to <c>true</c> to own the answer instead: the mount then throws
        /// <see cref="BifrostQL.Core.Resolvers.BifrostStatementTimeoutException"/> to the host with
        /// nothing written, and a middleware ahead of BifrostQL answers it (a 503, say). A host
        /// that sets this and does not catch the exception answers an empty HTTP 500.</para>
        /// </summary>
        public bool ThrowStatementTimeoutToHost { get; set; }
    }
}
