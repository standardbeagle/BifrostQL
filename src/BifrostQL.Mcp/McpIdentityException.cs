namespace BifrostQL.Mcp
{
    /// <summary>
    /// A request whose caller identity could not be established: no HTTP context, no
    /// credential, or one that does not (or no longer) resolve to a principal.
    ///
    /// <para>Its message is a CONSTANT: it names no issuer, token or user, so it
    /// carries no probe channel and nothing needs sanitizing downstream (invariant 3). It
    /// is a member of <c>BifrostMcpServerFactory</c>'s funnelled condition set, so like
    /// every other condition on this front door it reaches the wire as a mapped result and
    /// never escapes to the host (invariant 1).</para>
    /// </summary>
    internal sealed class McpIdentityException : Exception
    {
        internal McpIdentityException()
            : base(RefusalText)
        {
        }

        /// <summary>The same constant refusal, keeping the server-side cause.</summary>
        internal McpIdentityException(Exception inner)
            : base(RefusalText, inner)
        {
        }

        private const string RefusalText =
            "Authentication failed: this request did not present a valid identity.";
    }
}
