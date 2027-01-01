using BifrostQL.Core.Model;
using BifrostQL.Core.Modules;
using BifrostQL.Core.Schema;
using GraphQL;
using GraphQL.Types;

namespace BifrostQL.Core.Resolvers;

/// <summary>
/// Endpoint resolution shared by the intent executors
/// (<see cref="QueryIntentExecutor"/>, <see cref="MutationIntentExecutor"/>):
/// resolves an endpoint path to the same cached <see cref="Inputs"/> the HTTP
/// middleware and binary transport key their schemas by, and extracts required
/// entries from it. Fails fast — never a silent fallback to a different database.
/// </summary>
internal static class IntentEndpointResolver
{
    /// <summary>
    /// Key under which an endpoint's shared <see cref="Inputs"/> carry its own (lowercased)
    /// path, so request-time code that hands work back to an intent executor — approval
    /// replay, deferred undo — names the endpoint the request came from. Without it a
    /// multi-endpoint host refuses the intent (see <see cref="ResolveAsync"/>).
    /// </summary>
    internal const string EndpointInputKey = "endpoint";

    /// <summary>
    /// Resolves the endpoint's cached Inputs. A named endpoint must be registered
    /// (case-insensitive, matching the middleware's lowercase keying); a null
    /// endpoint is only valid when exactly one endpoint exists — with several
    /// registered, guessing could silently target the wrong database. Workflow definitions in
    /// <paramref name="services"/> that cannot be loaded refuse the intent like an invalid model.
    /// </summary>
    public static async Task<Inputs> ResolveAsync(PathCache<Inputs> endpoints, string? endpoint, IServiceProvider? services)
    {
        Workflows.WorkflowDefinitionsCheck.ThrowIfInvalid(services);
        if (endpoint is not null)
        {
            var key = endpoint.ToLowerInvariant();
            if (!endpoints.HasPath(key))
                throw new BifrostExecutionError($"Unknown BifrostQL endpoint '{endpoint}'.");
            return await endpoints.GetValueAsync(key);
        }

        if (endpoints.Count == 0)
            throw new BifrostExecutionError("No BifrostQL endpoints are registered.");
        if (endpoints.Count > 1)
            throw new BifrostExecutionError(
                "Multiple BifrostQL endpoints are registered; the intent's Endpoint is required.");

        return await endpoints.GetFirstValueAsync()
            ?? throw new BifrostExecutionError("No BifrostQL endpoints are registered.");
    }

    /// <summary>
    /// Wire text of an intent whose stamped profile this endpoint cannot serve: the registry no
    /// longer holds it, its model failed to build, or the endpoint has no per-profile cache to
    /// apply its metadata with. Constant, so it names neither the profile nor the endpoint.
    /// </summary>
    internal const string ProfileUnavailableMessage = "The request's profile is not available.";

    /// <summary>
    /// The <c>(model, schema)</c> an intent runs under: the model of the profile stamped in
    /// <paramref name="userContext"/> (<see cref="BifrostProfile.UserContextKey"/>), built by the
    /// endpoint's <see cref="ProfileModelCache"/> exactly as the GraphQL path builds it, or the
    /// endpoint's base model when no profile (or the system default) is stamped. This is the one
    /// place every intent-based front door gets its model, so a profile's metadata (hidden tables,
    /// read-only columns, policy, tenant and soft-delete keys) binds every adapter the same way it
    /// binds GraphQL.
    /// <para>Fail closed: a stamped profile the registry does not hold, whose build fails, or that
    /// carries a metadata overlay on an endpoint with no per-profile cache, is refused through
    /// <see cref="BifrostErrorSink.ServerFault"/> with <see cref="ProfileUnavailableMessage"/>,
    /// never served the base model. A stamped profile with no overlay that the registry does not
    /// hold (a module-set-only stamp) runs on the base model, which is its shape.</para>
    /// </summary>
    public static (IDbModel Model, ISchema? Schema) ResolveModel(
        Inputs inputs, IDictionary<string, object?>? userContext, string? endpoint, string site)
    {
        var profile = userContext is null ? null : BifrostProfile.FromUserContext(userContext);
        if (profile is null || string.Equals(profile.Name, ProfileNames.System.Default, StringComparison.Ordinal))
            return (GetRequired<IDbModel>(inputs, "model", endpoint), inputs.TryGetValue("dbSchema", out var baseSchema) ? baseSchema as ISchema : null);

        var cache = inputs.TryGetValue("profileModelCache", out var value) ? value as ProfileModelCache : null;
        if (cache is not null && cache.IsRegistered(profile.Name))
        {
            try
            {
                return cache.GetFor(profile.Name);
            }
            catch (Exception ex)
            {
                throw BifrostErrorSink.ServerFault(ProfileUnavailableMessage,
                    $"Profile '{profile.Name}' failed to build its model for endpoint '{endpoint}'.", site, ex);
            }
        }

        if (profile.Metadata is not { Count: > 0 })
            return (GetRequired<IDbModel>(inputs, "model", endpoint), inputs.TryGetValue("dbSchema", out var plainSchema) ? plainSchema as ISchema : null);

        throw BifrostErrorSink.ServerFault(ProfileUnavailableMessage,
            cache is null
                ? $"Profile '{profile.Name}' carries metadata, and endpoint '{endpoint}' has no per-profile model cache to apply it."
                : $"Profile '{profile.Name}' is not registered for endpoint '{endpoint}'.",
            site);
    }

    public static T GetRequired<T>(Inputs inputs, string key, string? endpoint) where T : class
    {
        if (!inputs.TryGetValue(key, out var value) || value is not T typed)
            throw new BifrostExecutionError(
                $"'{key}' is not configured for BifrostQL endpoint '{endpoint ?? "(default)"}'.");
        return typed;
    }
}
