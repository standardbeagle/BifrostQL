using System.Security.Claims;

namespace BifrostQL.Server.Auth
{
    /// <summary>
    /// Raised when an identity carries two or more different values for a claim that decides whose
    /// rows it is served. The message names the claim and never its values. Transports refuse the
    /// caller, as they do an unmapped issuer or a missing subject.
    /// </summary>
    internal sealed class AmbiguousClaimException : InvalidOperationException
    {
        public AmbiguousClaimException(string claimType)
            : base($"The identity carries more than one value for the claim '{claimType}'; rejecting.")
        {
        }
    }

    /// <summary>
    /// The one reading of a claim that must hold a single value: tenant, household, subject, issuer
    /// and provider, for local sign-in, outside providers, API tokens and every adapter.
    /// </summary>
    internal static class SingleValueClaim
    {
        /// <summary>
        /// The value of <paramref name="claimType"/>, read together with the other names the same
        /// claim arrives under (<paramref name="aliases"/>). Blank copies are ignored and a repeated
        /// value is one value. Null when there is no such claim; empty when every copy is blank, so a
        /// caller with a fallback for a missing claim can tell the two apart.
        /// Throws <see cref="AmbiguousClaimException"/> on two different values.
        /// </summary>
        internal static string? Read(ClaimsPrincipal principal, string claimType, params string[] aliases)
        {
            string? value = null;
            foreach (var type in aliases.Prepend(claimType))
            {
                foreach (var claim in principal.FindAll(type))
                {
                    if (string.IsNullOrWhiteSpace(claim.Value))
                        value ??= string.Empty;
                    else if (string.IsNullOrEmpty(value))
                        value = claim.Value;
                    else if (!string.Equals(value, claim.Value, StringComparison.Ordinal))
                        throw new AmbiguousClaimException(claimType);
                }
            }
            return value;
        }
    }
}
