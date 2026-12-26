using BifrostQL.Core.Auth;

namespace BifrostQL.Server
{
    /// <summary>
    /// The wire text for an access denial that only a write can raise on a row the caller can see:
    /// <c>policy-self-deny</c> and <c>policy-write-scope</c>.
    /// </summary>
    internal static class WriteOnlyRefusal
    {
        /// <summary>
        /// <paramref name="message"/> when it is exactly one of those refusals, otherwise null.
        /// Matched against Core's constants, so only their exact text is ever forwarded; every other
        /// denial stays deny-equals-absent.
        /// </summary>
        public static string? TextOf(string message)
            => message is SelfDeny.DeniedMessage or WriteScope.DeniedMessage ? message : null;
    }
}
