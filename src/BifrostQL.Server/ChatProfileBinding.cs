using System.Security.Claims;
using BifrostQL.Core.Modules;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>The outcome of <see cref="ChatProfileBinding.Stamp"/>.</summary>
    internal enum ProfilePinOutcome
    {
        /// <summary>No profile is pinned on the mount: the caller's context is left as projected.</summary>
        NotPinned,

        /// <summary>The pinned profile is stamped in the caller's context.</summary>
        Stamped,

        /// <summary>
        /// The caller may not run under the pinned profile: it does not satisfy the profile's
        /// <see cref="BifrostProfile.RequireRole"/>, or the host's identity projection already pinned
        /// the caller to a different profile. The request is refused (chat: 403 before the body is
        /// read; MCP: the sanitized identity refusal).
        /// </summary>
        Refused,
    }

    /// <summary>
    /// A profile the server pins on a mount (<see cref="BifrostChatOptions.Profile"/>, and
    /// <c>McpAuthOptions.Profile</c> in BifrostQL.Mcp): every request on the mount runs under that
    /// profile's model, whatever the client asks for. The client's own selection
    /// (<c>X-BifrostQL-Profile</c>, <c>?profile=</c>, see <see cref="BifrostProfileResolver"/>) is
    /// never read on these mounts, so it can neither widen the caller back to the raw schema nor
    /// pick another profile.
    /// <para>
    /// One rule for both mounts. The profile's <see cref="BifrostProfile.RequireRole"/> is checked
    /// exactly as <see cref="BifrostProfileResolver"/> checks it for GraphQL (authenticated principal
    /// in the role). A profile the host's <see cref="IBifrostAuthContextFactory"/> already stamped
    /// is a pin too: a different one is refused rather than overwritten, as the GraphQL path refuses
    /// a header naming another profile than the projected one (<c>BifrostExecutionSetup</c>).
    /// </para>
    /// </summary>
    internal static class ChatProfileBinding
    {
        /// <summary>
        /// Resolves the profile a mount pins, at startup: null when <paramref name="profileName"/> is
        /// null; otherwise the registered profile, or an <see cref="InvalidOperationException"/>
        /// naming <paramref name="site"/> and <paramref name="optionName"/> so a misspelled name stops
        /// the host instead of failing every request.
        /// </summary>
        internal static BifrostProfile? RequireRegistered(
            IServiceProvider services, string? profileName, string site, string optionName)
        {
            if (profileName is null)
                return null;
            if (string.IsNullOrWhiteSpace(profileName))
                throw new InvalidOperationException($"{site}: {optionName} is empty; name a registered profile or leave it unset.");
            var profile = services.GetService<BifrostProfileRegistry>()?.Get(profileName);
            if (profile is null)
                throw new InvalidOperationException(
                    $"{site}: {optionName} names profile '{profileName}', which is not registered. " +
                    "Register it with AddProfile (or BifrostQL:Profiles) on the host.");
            return profile;
        }

        /// <summary>
        /// Stamps <paramref name="pinned"/> in <paramref name="userContext"/> under
        /// <see cref="BifrostProfile.UserContextKey"/> when the caller may run under it. Call it after
        /// the identity projection and before anything reads the request body or the model.
        /// </summary>
        /// <param name="pinned">The mount's profile (from <see cref="RequireRegistered"/>); null = no pin.</param>
        /// <param name="user">The authenticated principal the identity was projected from, if any.</param>
        /// <param name="userContext">The caller's projected context; stamped in place.</param>
        /// <param name="logger">Receives the refusal reason (never the wire).</param>
        internal static ProfilePinOutcome Stamp(
            BifrostProfile? pinned, ClaimsPrincipal? user, IDictionary<string, object?> userContext, ILogger? logger)
        {
            if (pinned is null)
                return ProfilePinOutcome.NotPinned;

            if (pinned.RequireRole is { } role
                && (user?.Identity?.IsAuthenticated != true || !user.IsInRole(role)))
            {
                logger?.LogWarning("Pinned profile {Profile} requires role {Role}; the caller does not hold it.",
                    pinned.Name, role);
                return ProfilePinOutcome.Refused;
            }

            var projected = BifrostProfile.FromUserContext(userContext);
            if (projected is not null
                && !string.Equals(projected.Name, ProfileNames.System.Default, StringComparison.Ordinal)
                && !string.Equals(projected.Name, pinned.Name, StringComparison.OrdinalIgnoreCase))
            {
                logger?.LogWarning(
                    "Pinned profile {Profile} differs from profile {Projected} the identity projection stamped; refusing.",
                    pinned.Name, projected.Name);
                return ProfilePinOutcome.Refused;
            }

            userContext[BifrostProfile.UserContextKey] = pinned;
            return ProfilePinOutcome.Stamped;
        }
    }
}
