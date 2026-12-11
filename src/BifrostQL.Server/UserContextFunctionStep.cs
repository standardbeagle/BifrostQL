using System.Security.Claims;
using BifrostQL.Core.Auth;
using BifrostQL.Core.Model;
using BifrostQL.Core.Resolvers;
using BifrostQL.Core.Schema;
using GraphQL;
using Microsoft.AspNetCore.Http;
using Microsoft.Extensions.DependencyInjection;
using Microsoft.Extensions.Logging;

namespace BifrostQL.Server
{
    /// <summary>
    /// Raised when the <c>user-context-function</c> returns no row for the caller: the database
    /// does not know this identity (unknown, archived, or bound to another subject). Every gate
    /// maps it to its refused-identity answer (403 on the HTTP mounts, a refused login on the raw
    /// wire adapters). The message is constant and names nothing.
    /// </summary>
    internal sealed class UserContextRefusedException : Exception
    {
        public UserContextRefusedException()
            : base("The user-context function returned no row for the caller; refusing.")
        {
        }
    }

    /// <summary>
    /// What registration already knows about each endpoint's <c>user-context-function</c>, so a host
    /// that never names one pays nothing for the feature: no model load inside identity projection,
    /// and no change to how a database outage is answered. An endpoint whose metadata comes only
    /// from configuration rules is decided at registration (the rules are applied to <c>:root</c>
    /// exactly as the model loader applies them). An endpoint with metadata sources (a file or a
    /// database table) may get its root keys from them, so it stays undecided and its model is
    /// loaded to find out. An endpoint with no entry is undecided.
    /// </summary>
    internal sealed class UserContextFunctionDeclarations
    {
        private readonly Dictionary<string, bool?> _byPath = new(StringComparer.Ordinal);

        /// <summary>Records <paramref name="path"/> (the PathCache key) from its rules and sources.</summary>
        public void Add(string path, IReadOnlyCollection<string> rules, IReadOnlyCollection<IMetadataSource> sources)
            => _byPath[path] = Declares(rules, sources);

        /// <summary>True or false when registration decided it, null when only the model can tell.</summary>
        public bool? For(string path) => _byPath.TryGetValue(path, out var declared) ? declared : null;

        internal static bool? Declares(IReadOnlyCollection<string> rules, IReadOnlyCollection<IMetadataSource> sources)
        {
            if (sources.Count > 0)
                return null;
            var root = new Dictionary<string, object?>(StringComparer.OrdinalIgnoreCase);
            new MetadataLoader(rules).ApplyDatabaseMetadata(root);
            return root.ContainsKey(MetadataKeys.Security.UserContextFunction);
        }
    }

    /// <summary>
    /// The <c>user-context-function</c> step of the default <see cref="IBifrostAuthContextFactory"/>:
    /// after the identity mapping and before the grant resolver, it calls the function the endpoint
    /// model names and merges its row into the context. Living inside the factory is what makes it
    /// reach every front door: the GraphQL, OData, S3, feeds, chat and binary WebSocket mounts, gRPC,
    /// MCP, and the pgwire, RESP and LDAP logins all project through
    /// <see cref="IBifrostAuthContextFactory.CreateUserContextAsync"/>, and nothing else.
    /// <para>Which model: the key is model-level, but identity is host-wide, so at most one
    /// registered endpoint may declare it and that endpoint's connection runs the call. Two
    /// declaring endpoints refuse every authenticated caller (a server fault), rather than pick one.
    /// The key is read from the endpoint's base model, so a profile's metadata cannot change it.</para>
    /// <para>Cost and lifetime: one call per projection, nothing cached across projections (the
    /// grant resolver's rule, invariant 13). That is once per HTTP request, binary message, gRPC
    /// call or MCP tool call, and once per connection login on pgwire, RESP and LDAP. Finding the
    /// declaring endpoint needs no model when registration decided it from configuration
    /// (<see cref="UserContextFunctionDeclarations"/>); otherwise it loads the endpoint's model on
    /// first use, cached by <see cref="PathCache{T}"/> for the process, and a failed load refuses
    /// the caller (it might have named a function).</para>
    /// </summary>
    internal static class UserContextFunctionStep
    {
        /// <summary>
        /// Calls the configured function for <paramref name="userContext"/>'s identity and merges the
        /// row. No endpoint declaring the key leaves the context untouched. Throws
        /// <see cref="UserContextRefusedException"/> for no row, a <see cref="BifrostExecutionError"/>
        /// (already logged as a server fault) for a failed call or a misconfigured host, and
        /// <see cref="OperationCanceledException"/> when the caller cancelled.
        /// </summary>
        internal static async ValueTask ApplyAsync(
            HttpContext context, IServiceProvider services, BifrostContext userContext,
            CancellationToken cancellationToken)
        {
            var cache = services.GetService<PathCache<Inputs>>();
            if (cache is null || cache.Count == 0)
                return;

            // The fault seam logs through the host's logger; first writer wins, as at every attach site.
            BifrostErrorSink.Attach(services.GetService<ILoggerFactory>()?.CreateLogger(nameof(BifrostErrorSink)));

            var target = await FindDeclaringEndpointAsync(cache, services.GetService<UserContextFunctionDeclarations>());
            if (target is null)
                return;

            var identity = userContext.Identity
                ?? throw new InvalidOperationException("The user context carries no identity to call the user-context function with.");
            // The model's configured user-audit-key, when the identity already carries it, is as
            // much who the caller is as user_id: the function may not replace it.
            var assertedKeys = UserContextFunction.AssertedIdentityKeys(target.Value.Config, userContext);
            var argumentValues = UserContextArgumentReader.Read(
                target.Value.Config.Arguments, context, context.User,
                services.GetService<ILoggerFactory>()?.CreateLogger(nameof(UserContextFunctionStep)));
            var row = await UserContextFunction.InvokeAsync(
                target.Value.Config, target.Value.ConnFactory, identity.Id, VerifiedEmail(identity, context.User),
                cancellationToken, assertedKeys, argumentValues);
            if (row is null)
                throw new UserContextRefusedException();
            UserContextFunction.Apply(userContext, row, assertedKeys);
        }

        /// <summary>
        /// Asks the configured function whether it still accepts <paramref name="userId"/> /
        /// <paramref name="email"/>, without a user context to merge into: the API-token handler
        /// calls it to refuse (401) a token whose person the function no longer admits (archived,
        /// unbound, or resolved to another person), before the request is projected. Returns
        /// <c>Declared = false</c> when no endpoint names a function; otherwise the row, or null for
        /// no row. Faults throw as <see cref="ApplyAsync"/>'s do. The function runs again in the
        /// projection: identity is never cached (invariant 13).
        /// <para>The function is called exactly as the projection that follows will call it: its
        /// <c>user-context-function-args</c> are read by <see cref="UserContextArgumentReader"/> from
        /// <paramref name="context"/> (the token request's cookies and headers, NULL where the front
        /// door suppresses them) and from <paramref name="principal"/>, the principal the token
        /// authenticates as, so a <c>claim:</c> argument sees the token caller's claims and nothing
        /// of a sign-in. Called with other arguments, the probe could admit a person the projection
        /// then resolves into another account.</para>
        /// </summary>
        internal static async ValueTask<(bool Declared, IReadOnlyDictionary<string, object?>? Row)> ProbeAsync(
            HttpContext context, ClaimsPrincipal principal, string userId, string? email, CancellationToken cancellationToken)
        {
            var services = context.RequestServices;
            var cache = services.GetService<PathCache<Inputs>>();
            if (cache is null || cache.Count == 0)
                return (false, null);
            BifrostErrorSink.Attach(services.GetService<ILoggerFactory>()?.CreateLogger(nameof(BifrostErrorSink)));
            var target = await FindDeclaringEndpointAsync(cache, services.GetService<UserContextFunctionDeclarations>());
            if (target is null)
                return (false, null);
            var argumentValues = UserContextArgumentReader.Read(
                target.Value.Config.Arguments, context, principal,
                services.GetService<ILoggerFactory>()?.CreateLogger(nameof(UserContextFunctionStep)));
            var row = await UserContextFunction.InvokeAsync(
                target.Value.Config, target.Value.ConnFactory, userId, email, cancellationToken,
                argumentValues: argumentValues);
            return (true, row);
        }

        /// <summary>
        /// The claim types named by the declaring endpoint's <c>claim:</c> arguments (with their
        /// inbound aliases), which a re-issued session cookie keeps so the function receives them
        /// on every later request. Empty when no endpoint declares the function or names a claim,
        /// and when the declaring endpoint cannot be found (the projection then refuses the caller
        /// itself, with the fault logged).
        /// </summary>
        internal static async ValueTask<IReadOnlySet<string>> CarriedClaimTypesAsync(IServiceProvider services)
        {
            var empty = (IReadOnlySet<string>)new HashSet<string>();
            var cache = services.GetService<PathCache<Inputs>>();
            if (cache is null || cache.Count == 0 || !MayApply(services))
                return empty;
            try
            {
                var target = await FindDeclaringEndpointAsync(cache, services.GetService<UserContextFunctionDeclarations>());
                return target is null ? empty : UserContextArgumentReader.ClaimTypes(target.Value.Config.Arguments);
            }
            catch (Exception ex) when (ex is not OperationCanceledException)
            {
                return empty;
            }
        }

        /// <summary>
        /// For the synchronous projection, which may not wait on a model load or a database call:
        /// true unless every registered endpoint is known not to declare the key, from registration
        /// (<see cref="UserContextFunctionDeclarations"/>) or from its loaded model. An undecided
        /// endpoint whose model has not loaded might declare it, so it counts as declaring (fail closed).
        /// </summary>
        internal static bool MayApply(IServiceProvider? services)
        {
            var cache = services?.GetService<PathCache<Inputs>>();
            if (cache is null)
                return false;
            var declarations = services!.GetService<UserContextFunctionDeclarations>();
            foreach (var path in cache.Paths)
            {
                switch (declarations?.For(path))
                {
                    case false:
                        continue;
                    case true:
                        return true;
                }
                if (!cache.TryGetLoaded(path, out var inputs))
                    return true;
                if (inputs.TryGetValue("model", out var model) && model is IDbModel loaded
                    && loaded.GetMetadataValue(MetadataKeys.Security.UserContextFunction) is not null)
                    return true;
            }
            return false;
        }

        /// <summary>
        /// The email passed to the function: the identity's email, unless the principal carries an
        /// <c>email_verified</c> claim that is not <c>true</c>, in which case NULL. A provider that
        /// sends no such claim (Microsoft Entra, local auth) is trusted as is; one that sends it
        /// (Google, most OIDC providers) is held to it. A function that matches people by email
        /// should still bind and then check the subject, so a later change of email at the provider
        /// cannot move a subject onto another person.
        /// </summary>
        internal static string? VerifiedEmail(AppIdentity identity, ClaimsPrincipal? principal)
        {
            if (string.IsNullOrWhiteSpace(identity.Email))
                return null;
            // A mapped OIDC identity already has no email when the provider refuted it (the mapper
            // applies the same rule before UseUiAuth's cookie re-issue drops the raw claim); this
            // holds it for a principal read without a mapper, such as an unmapped bearer token.
            return BifrostQL.Server.Auth.EmailVerification.IsRefuted(principal) ? null : identity.Email;
        }

        private static async Task<(UserContextFunctionConfig Config, IDbConnFactory ConnFactory)?> FindDeclaringEndpointAsync(
            PathCache<Inputs> cache, UserContextFunctionDeclarations? declarations)
        {
            (UserContextFunctionConfig Config, IDbConnFactory ConnFactory, string Path)? found = null;
            foreach (var path in cache.Paths)
            {
                // Decided at registration not to declare it: no model load on the identity path.
                if (declarations?.For(path) == false)
                    continue;
                Inputs inputs;
                try
                {
                    inputs = await cache.GetValueAsync(path);
                }
                catch (ConnectionNotConfiguredException) when (declarations?.For(path) != true)
                {
                    // An endpoint with no connection yet (deferred-connection hosts) has no model,
                    // so it declares nothing, unless its configuration already names a function.
                    // Any other load failure propagates and refuses.
                    continue;
                }

                if (!inputs.TryGetValue("model", out var modelValue) || modelValue is not IDbModel model)
                    continue;
                var config = UserContextFunctionConfig.FromModel(model);
                if (config is null)
                    continue;
                if (found is not null)
                    throw BifrostErrorSink.ServerFault(UserContextFunction.WireMessage,
                        $"Endpoints '{found.Value.Path}' and '{path}' both declare user-context-function; identity is " +
                        "host-wide, so at most one endpoint may name it. Every authenticated caller is refused.",
                        UserContextFunction.Site);
                if (!inputs.TryGetValue("connFactory", out var factoryValue) || factoryValue is not IDbConnFactory factory)
                    throw BifrostErrorSink.ServerFault(UserContextFunction.WireMessage,
                        $"Endpoint '{path}' declares user-context-function but has no connection factory.",
                        UserContextFunction.Site);
                found = (config, factory, path);
            }
            return found is null ? null : (found.Value.Config, found.Value.ConnFactory);
        }
    }
}
